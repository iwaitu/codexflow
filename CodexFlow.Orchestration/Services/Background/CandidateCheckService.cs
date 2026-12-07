using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CodexFlow.Application.Jobs;
using CodexFlow.Application.Jobs.Dtos;
using CodexFlow.Contracts;
using CodexFlow.Core.Abstractions;
using CodexFlow.Core.Execution;
using CodexFlow.Core.Gateway;
using CodexFlow.Core.Services;
using CodexFlow.Core.Workers;
using CodexFlow.Domain.Jobs;
using CodexFlow.Orchestration.Hosting;
using CodexFlow.Services.Verification;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace CodexFlow.Services.Background;

/// <summary>Checks a retained failed attempt without changing the worker outcome or promoting an artifact.</summary>
public sealed class CandidateCheckService(IServiceScopeFactory scopes, IConfiguration config, IHostApplicationLifetime host,
    ILogger<CandidateCheckService> logger) : IHostedService
{
    private readonly string owner = Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim startGate = new(1);
    private readonly ConcurrentDictionary<string, Task> running = new();

    public static void Project(BackgroundJobDto view, JobViewSnapshot job)
    {
        if (!IsCandidateEligibleStatus(job.StatusCode) || !IsForge(job.JobType)) return;
        var result = Parse(job.ResultPayloadJson);
        view.CandidateCommit = CandidateCommit(result, job.Attempt);
        view.CandidateCheck = ReadReceipt(result, job.Attempt, view.CandidateCommit);
    }

    public async Task<(int Status, CandidateCheckReceipt? Check)> RequestAsync(string userId, CandidateCheckRequest request, CancellationToken ct)
    {
        await startGate.WaitAsync(ct);
        try
        {
            using var scope = scopes.CreateScope();
            var sp = scope.ServiceProvider;
            var session = await sp.GetRequiredService<IGatewayChatStore>().GetSession(request.SessionId);
            if (session?.UserId != userId) return (404, null);
            var jobs = sp.GetRequiredService<IWorkerJobStore>();
            var job = (await jobs.FindContinuationAsync(request.JobId, ct))?.Job;
            if (job is null || job.SessionId != request.SessionId) return (404, null);
            var result = Parse(job.ResultPayloadJson);
            var commit = CandidateCommit(result, job.Attempt);
            if (!IsCandidateEligibleStatus(job.Status) || !IsForge(job.JobType) || job.Attempt != request.ExpectedAttempt ||
                commit is null || commit != request.ExpectedCommit) return (409, null);
            var current = ReadReceipt(result, job.Attempt, commit);
            if (current is not null && (current.Status is not ("failed" or "interrupted") ||
                current.OperationId != request.ExpectedOperationId)) return (200, current);
            if (current is null && request.ExpectedOperationId is not null) return (409, null);
            var payload = Parse(job.PayloadJson);
            var baseline = payload?["taskBaseCommit"]?.ToString();
            var retainedPath = result!["worktreePath"]?.ToString();
            if (payload is null || payload["userId"]?.ToString() != userId || payload["sessionId"]?.ToString() != request.SessionId ||
                !HasMatchingTaskIdentity(job.TaskId, payload) || !PinnedCommitSnapshotBuilder.IsFullCommitId(baseline) ||
                string.IsNullOrEmpty(retainedPath) || !Path.IsPathFullyQualified(retainedPath)) return (409, null);
            var inspector = new GitArtifactInspector();
            var runtime = sp.GetService<ISessionStore>() is { } sessionStore ? await sessionStore.GetSessionAsync(request.SessionId, ct) : null;
            if (runtime is not null && (runtime.Id != request.SessionId || runtime.UserId != userId)) return (404, null);
            string? repo;
            try
            {
                repo = await ForgeArtifactVerificationService.ResolveAuthorizedRepositoryAsync(session.WorkspacePath,
                    runtime?.ProjectUrl?.AbsoluteUri ?? session.ProjectUrl, job.PayloadJson, inspector, ct);
                if (repo is null || !LocalRepositoryAuthorization.Evaluate(repo, session.WorkspacePath, config).Allowed ||
                    await inspector.FindRegisteredWorktreeAsync(repo, retainedPath, ct) is not { Prunable: false } registered ||
                    !Directory.Exists(registered.Path) || LocalRepositoryAuthorization.ContainsLink(retainedPath) ||
                    !await inspector.IsAncestorAsync(repo, baseline!, commit, ct)) return (409, null);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or
                UnauthorizedAccessException or ArgumentException)
            {
                logger.LogDebug(ex, "Could not establish repository identity for candidate job {JobId}", job.JobId);
                return (409, null);
            }

            var receipt = new CandidateCheckReceipt("candidate-check:" + Guid.NewGuid().ToString("N"), job.Attempt,
                commit, "working", "preparing", [], null, null, DateTimeOffset.UtcNow, null);
            if (!await SaveAsync(sp, job, result, receipt, ct)) return (409, null);
            var operation = RunAsync(job, repo, baseline!, receipt, host.ApplicationStopping);
            running[receipt.OperationId] = operation;
            _ = ObserveAsync(receipt.OperationId, operation);
            return (200, receipt);
        }
        finally { startGate.Release(); }
    }

    private async Task ObserveAsync(string id, Task operation)
    {
        try { await operation; }
        catch (Exception ex) { logger.LogError(ex, "Candidate check {OperationId} could not record its outcome", id); }
        finally { running.TryRemove(id, out _); }
    }

    // Registered only by CodexFlow.Local, after its exclusive data-directory lock has been acquired.
    public async Task StartAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        foreach (var id in await sp.GetRequiredService<ICandidateCheckStore>().ReadWorkingIdsAsync(ct))
        {
            var job = (await sp.GetRequiredService<IWorkerJobStore>().FindContinuationAsync(id, ct))?.Job;
            var result = Parse(job?.ResultPayloadJson);
            if (job is null || result is null || result["candidateCheck"]?["owner"]?.GetValue<string>() == owner) continue;
            var previous = ReadReceipt(result, job.Attempt, CandidateCommit(result, job.Attempt));
            if (previous?.Status == "working")
                await SaveAsync(sp, job, result, previous with { Status = "interrupted", Reason = "HostRestarted", CompletedAtUtc = DateTimeOffset.UtcNow }, ct);
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.WhenAll(running.Values).WaitAsync(ct);

    private async Task RunAsync(BackgroundJob source, string repo, string baseline, CandidateCheckReceipt check, CancellationToken stopping)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        deadline.CancelAfter(TimeSpan.FromMinutes(20));
        var ct = deadline.Token;
        string? reason;
        try { reason = await ExecuteAsync(); }
        catch (OperationCanceledException) { reason = stopping.IsCancellationRequested ? "HostStopping" : "Timeout"; }
        catch (Exception ex) {
            logger.LogWarning(ex, "Candidate check {OperationId} failed at {Stage}", check.OperationId, check.Stage);
            reason = "CandidateExecutionError";
        }
        check = check with { Status = stopping.IsCancellationRequested ? "interrupted" : reason is null ? "passed" : "failed",
            Stage = "finished", Reason = reason, CompletedAtUtc = DateTimeOffset.UtcNow };
        await UpdateAsync(CancellationToken.None);

        async Task<string?> ExecuteAsync()
        {
            var inspector = new GitArtifactInspector();
            var toolchain = await ResolveCandidateToolchainAsync(inspector, repo, baseline, check.Commit, ct);
            if (toolchain is null) return "UnsupportedCandidateProjectType";

            var isolation = sp.GetRequiredService<IOptionsMonitor<IsolationOptions>>().CurrentValue;
            var context = new TrustedExecutionContext {
                UserId = Parse(source.PayloadJson)!["userId"]!.GetValue<string>(), SessionId = source.SessionId!,
                JobId = source.JobId, AttemptId = check.OperationId,
                TaskId = string.IsNullOrWhiteSpace(source.TaskId) ? source.JobId : source.TaskId,
                WorkspaceRoot = repo, BaseCommit = check.Commit, Scope = ExportScope.Empty,
                ScopeHash = TrustedExecutionContextFactory.ComputeScopeHash(ExportScope.Empty),
                Deadline = DateTimeOffset.UtcNow.AddMinutes(20), Limits = isolation.Limits
            };

            return toolchain switch
            {
                "dotnet" => await RunDotNetAsync(isolation, context),
                "node" => await RunNodeAsync(isolation, context),
                "python" => await RunPythonAsync(isolation, context),
                _ => "UnsupportedCandidateProjectType"
            };
        }

        async Task<string?> RunDotNetAsync(IsolationOptions isolation, TrustedExecutionContext context)
        {
            var image = FirstNonEmpty(
                config["ArtifactVerification:Image"],
                isolation.ExecutableImages.GetValueOrDefault("dotnet"),
                isolation.CommandImage);
            if (string.IsNullOrWhiteSpace(image)) return "DotNetImageNotConfigured";
            if (!string.IsNullOrWhiteSpace(isolation.RestoreCacheHostPath) && !Directory.Exists(isolation.RestoreCacheHostPath))
                return "OfflineNuGetCacheUnavailable";

            var hasNuGetCache = (!string.IsNullOrWhiteSpace(isolation.RestoreCacheHostPath) && Directory.Exists(isolation.RestoreCacheHostPath)) ||
                RestoreOverlayLocator.Resolve(isolation.RestoreOverlayRoot, source.SessionId) is not null;

            var opened = await sp.GetRequiredService<DockerIsolatedExecutionService>().OpenSessionAsync(
                context, new(image, PinToBaseCommit: true) { CandidateSourceOnly = true, CandidateToolchain = "dotnet" }, ct);
            if (!opened.Decision.IsAllowed || opened.Session is null) return opened.Decision.ReasonCode;
            await using var container = opened.Session;
            var runner = CreateRunner(container);
            var failure = await new DotNetProjectVerifier().VerifyAsync(runner, ct);
            if (runner.Receipt.TestsPassed || runner.Receipt.TestCount > 0)
                check = check with { TestCount = runner.Receipt.TestCount };
            if (failure == "ArtifactRestoreFailed" && !hasNuGetCache) return "OfflineNuGetCacheUnavailable";
            return failure;
        }

        async Task<string?> RunNodeAsync(IsolationOptions isolation, TrustedExecutionContext context)
        {
            var image = config["ArtifactVerification:NodeImage"] ?? isolation.ExecutableImages.GetValueOrDefault("npm");
            if (string.IsNullOrWhiteSpace(image)) return "NodeImageNotConfigured";
            var cache = isolation.NpmCacheHostPath;
            if (string.IsNullOrWhiteSpace(cache) || !Directory.Exists(cache)) return "OfflineNpmCacheUnavailable";
            var opened = await sp.GetRequiredService<DockerIsolatedExecutionService>().OpenSessionAsync(
                context, new(image, PinToBaseCommit: true) { CandidateSourceOnly = true, CandidateToolchain = "node" }, ct);
            if (!opened.Decision.IsAllowed || opened.Session is null) return opened.Decision.ReasonCode;
            await using var container = opened.Session;
            var runner = CreateRunner(container);
            var restore = await runner.RunAsync("restore", NodeArtifactVerificationCommands.Restore(), ct);
            if (!VerificationStageRunner.Succeeded(restore)) return "OfflineNpmRestoreFailed";
            var tests = await runner.RunAsync("test", ["npm", "test"], ct);
            var tap = tests.Stdout.IndexOf("TAP version 13", StringComparison.Ordinal);
            var count = 0;
            var evidence = tap >= 0 && TestEvidence.TryAcceptNodeTap(Encoding.UTF8.GetBytes(tests.Stdout[tap..]), out count);
            if (evidence) check = check with { TestCount = count };
            var build = await runner.RunAsync("build", ["npm", "run", "build"], ct);
            if (!VerificationStageRunner.Succeeded(tests)) return "NodeTestsFailed";
            if (!evidence) return "NodeTestEvidenceMissing";
            return VerificationStageRunner.Succeeded(build) ? null : "NodeBuildFailed";
        }

        async Task<string?> RunPythonAsync(IsolationOptions isolation, TrustedExecutionContext context)
        {
            var image = FirstNonEmpty(
                config["ArtifactVerification:PythonImage"],
                isolation.ExecutableImages.GetValueOrDefault("python3"),
                isolation.ExecutableImages.GetValueOrDefault("python"));
            if (string.IsNullOrWhiteSpace(image)) return "PythonImageNotConfigured";
            var cache = isolation.PipWheelhouseHostPath;
            if (string.IsNullOrWhiteSpace(cache) || !Directory.Exists(cache)) return "OfflinePipWheelhouseUnavailable";

            var opened = await sp.GetRequiredService<DockerIsolatedExecutionService>().OpenSessionAsync(
                context, new(image, PinToBaseCommit: true) { CandidateSourceOnly = true, CandidateToolchain = "python" }, ct);
            if (!opened.Decision.IsAllowed || opened.Session is null) return opened.Decision.ReasonCode;
            await using var container = opened.Session;
            var runner = CreateRunner(container);
            var failure = await new PythonProjectVerifier().VerifyAsync(runner, ct);
            if (runner.Receipt.TestsPassed || runner.Receipt.TestCount > 0)
                check = check with { TestCount = runner.Receipt.TestCount };
            return failure;
        }

        VerificationStageRunner CreateRunner(IIsolatedExecutionSession container)
        {
            VerificationStageRunner? runner = null;
            runner = new VerificationStageRunner(
                container,
                new(),
                source.JobId,
                logger,
                async (stage, token) =>
                {
                    check = check with { Stage = stage };
                    if (!await UpdateAsync(token)) throw new InvalidOperationException("Candidate was replaced before stage execution.");
                },
                (stage, result, evidence, _) =>
                {
                    check = check with
                    {
                        ImageId = runner!.Receipt.VerificationImageId,
                        Stages =
                        [
                            ..check.Stages,
                            new CandidateCheckStage(stage, result.ExitCode, VerificationStageRunner.Succeeded(result), evidence.OutputHash)
                        ]
                    };
                    return Task.CompletedTask;
                });
            return runner;
        }

        async Task<bool> UpdateAsync(CancellationToken token)
        {
            var job = (await sp.GetRequiredService<IWorkerJobStore>().FindContinuationAsync(source.JobId, token))?.Job;
            var result = Parse(job?.ResultPayloadJson);
            if (job is null || job.SessionId != source.SessionId || job.Status != source.Status || job.Attempt != source.Attempt ||
                job.TaskId != source.TaskId || job.JobType != source.JobType || job.PayloadJson != source.PayloadJson ||
                CandidateCommit(result, job.Attempt) != check.Commit || result!["candidateCheck"]?["operationId"]?.GetValue<string>() != check.OperationId ||
                result["candidateCheck"]?["owner"]?.GetValue<string>() != owner || result["candidateCheck"]?["status"]?.GetValue<string>() != "working")
                return false;
            var original = Parse(source.ResultPayloadJson)!;
            original.Remove("candidateCheck");
            result.Remove("candidateCheck");
            if (!JsonNode.DeepEquals(original, result)) return false;
            return await SaveAsync(sp, job, result, check, token);
        }
    }

    private async Task<bool> SaveAsync(IServiceProvider sp, BackgroundJob job, JsonObject result, CandidateCheckReceipt check, CancellationToken ct)
    {
        var record = JsonSerializer.SerializeToNode(check, CandidateCheckJson.Default.CandidateCheckReceipt)!.AsObject();
        record["owner"] = owner;
        result["candidateCheck"] = record;
        if (!await sp.GetRequiredService<ICandidateCheckStore>().CompareExchangeAsync(job, result.ToJsonString(), ct)) return false;
        try {
            if (sp.GetService<ICodexGateway>() is { } gateway)
                await gateway.PublishEventAsync(job.SessionId!, new GatewaySseEvent {
                    Type = GatewaySseEventType.SystemMessage, Payload = new Dictionary<string, object?> {
                        ["noticeType"] = "background_job_changed", ["content"] = "", ["jobId"] = job.JobId,
                        ["attempt"] = job.Attempt, ["operationId"] = check.OperationId
                    }
                }, ct);
        } catch (Exception ex) { logger.LogDebug(ex, "Candidate check notification could not be delivered"); }
        return true;
    }

    private static readonly string[] PythonProjectMarkers = ["pyproject.toml", "requirements.txt", "setup.py", "setup.cfg"];

    private static bool IsCandidateEligibleStatus(BackgroundJobStatus status)
        => status is BackgroundJobStatus.Failed or BackgroundJobStatus.FailedRecoveryNeeded;

    private static bool IsForge(string kind) => WorkerJobTypes.TryResolveWorkerType(kind, out var type) && type == CodexFlow.Core.Protocols.WorkerType.Forge;

    private static bool HasMatchingTaskIdentity(string? jobTaskId, JsonObject payload)
    {
        if (jobTaskId is { Length: > 0 } && string.IsNullOrWhiteSpace(jobTaskId)) return false;
        string? payloadTaskId = null;
        if (payload.TryGetPropertyValue("taskId", out var node) && node is not null)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out payloadTaskId)) return false;
            if (payloadTaskId is { Length: > 0 } && string.IsNullOrWhiteSpace(payloadTaskId)) return false;
        }

        var normalizedJobTask = string.IsNullOrEmpty(jobTaskId) ? null : jobTaskId;
        var normalizedPayloadTask = string.IsNullOrEmpty(payloadTaskId) ? null : payloadTaskId;
        return string.Equals(normalizedJobTask, normalizedPayloadTask, StringComparison.Ordinal);
    }

    private static async Task<string?> ResolveCandidateToolchainAsync(
        GitArtifactInspector inspector, string repo, string baseline, string commit, CancellationToken ct)
    {
        var treePaths = (await inspector.ListTreePathsAsync(repo, commit, ct))
            .Where(path => !PinnedCommitSnapshotBuilder.IsExcludedFromCandidate(path))
            .ToArray();
        var hasDotNet = treePaths.Any(path =>
            (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
             path.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) ||
             path.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase)) &&
            WorkspacePath.TryNormalizeStrict(path, out _, out _));
        var hasNode = treePaths.Any(path => string.Equals(path, NodeArtifactVerificationCommands.Project, StringComparison.Ordinal));
        var hasPython = treePaths.Any(path => PythonProjectMarkers.Contains(path, StringComparer.Ordinal));

        if (hasDotNet && hasNode)
        {
            var changed = await inspector.GetChangedPathsAsync(repo, baseline, commit, ct);
            if (changed.Count > 0 && !changed.Any(IsDotNetChangedPath) && changed.Any(IsNodeChangedPath))
            {
                return "node";
            }

            return "dotnet";
        }

        if (hasDotNet) return "dotnet";
        if (hasNode) return "node";
        if (hasPython) return "python";
        return null;
    }

    private static bool IsDotNetChangedPath(string path)
    {
        var fileName = Path.GetFileName(path);
        return path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".fs", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".vb", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".props", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".targets", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fileName, "nuget.config", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fileName, "packages.lock.json", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fileName, "global.json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNodeChangedPath(string path)
    {
        var fileName = Path.GetFileName(path);
        return string.Equals(fileName, NodeArtifactVerificationCommands.Project, StringComparison.Ordinal) ||
               string.Equals(fileName, "package-lock.json", StringComparison.Ordinal) ||
               path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".cjs", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".jsx", StringComparison.OrdinalIgnoreCase);
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    private static string? CandidateCommit(JsonObject? result, int attempt)
    {
        if (result?["worktreeRetained"]?.GetValueKind() != JsonValueKind.True || result["artifactManifest"] is not null ||
            result["worktreePath"] is not JsonValue path || !path.TryGetValue<string>(out var retained) ||
            string.IsNullOrWhiteSpace(retained) || !Path.IsPathFullyQualified(retained)) return null;
        if (result["failureContext"] is { } failure &&
            (failure is not JsonObject context || context["attempt"] is not JsonValue value ||
             !value.TryGetValue<int>(out var recordedAttempt) || recordedAttempt != attempt)) return null;
        var commit = result["commitHash"]?.ToString();
        return PinnedCommitSnapshotBuilder.IsFullCommitId(commit) ? commit : null;
    }

    private static CandidateCheckReceipt? ReadReceipt(JsonObject? result, int attempt, string? commit)
    {
        if (commit is null || result?["candidateCheck"] is not JsonObject stored) return null;
        try {
            var check = stored.Deserialize(CandidateCheckJson.Default.CandidateCheckReceipt);
            return check?.Commit == commit && check.Attempt == attempt ? check : null;
        } catch (JsonException) { return null; }
    }

    private static JsonObject? Parse(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonNode.Parse(json) as JsonObject; } catch (JsonException) { return null; }
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(CandidateCheckReceipt))]
internal partial class CandidateCheckJson : JsonSerializerContext;
