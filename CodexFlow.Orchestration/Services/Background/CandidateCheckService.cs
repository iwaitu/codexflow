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
        if (job.StatusCode is not BackgroundJobStatus.Failed || !IsForge(job.JobType)) return;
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
            if (job.Status != BackgroundJobStatus.Failed || !IsForge(job.JobType) || job.Attempt != request.ExpectedAttempt ||
                commit is null || commit != request.ExpectedCommit) return (409, null);
            var current = ReadReceipt(result, job.Attempt, commit);
            if (current is not null && (current.Status is not ("failed" or "interrupted") ||
                current.OperationId != request.ExpectedOperationId)) return (200, current);
            if (current is null && request.ExpectedOperationId is not null) return (409, null);
            var payload = Parse(job.PayloadJson);
            var baseline = payload?["taskBaseCommit"]?.ToString();
            var retainedPath = result!["worktreePath"]?.ToString();
            if (payload?["userId"]?.ToString() != userId || payload["sessionId"]?.ToString() != request.SessionId ||
                string.IsNullOrWhiteSpace(job.TaskId) || payload["taskId"]?.ToString() != job.TaskId || !PinnedCommitSnapshotBuilder.IsFullCommitId(baseline) ||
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
                    await inspector.FindRegisteredWorktreeAsync(repo, retainedPath, ct) is not { Prunable: false } ||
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
            var operation = RunAsync(job, repo, receipt, host.ApplicationStopping);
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

    private async Task RunAsync(BackgroundJob source, string repo, CandidateCheckReceipt check, CancellationToken stopping)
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
            var isolation = sp.GetRequiredService<IOptionsMonitor<IsolationOptions>>().CurrentValue;
            var image = config["ArtifactVerification:NodeImage"] ?? isolation.ExecutableImages.GetValueOrDefault("npm");
            if (string.IsNullOrWhiteSpace(image)) return "NodeImageNotConfigured";
            var cache = isolation.NpmCacheHostPath;
            if (string.IsNullOrWhiteSpace(cache) || !Directory.Exists(cache)) return "OfflineNpmCacheUnavailable";
            var context = new TrustedExecutionContext {
                UserId = Parse(source.PayloadJson)!["userId"]!.GetValue<string>(), SessionId = source.SessionId!,
                JobId = source.JobId, AttemptId = check.OperationId, TaskId = source.TaskId!, WorkspaceRoot = repo,
                BaseCommit = check.Commit, Scope = ExportScope.Empty, ScopeHash = TrustedExecutionContextFactory.ComputeScopeHash(ExportScope.Empty),
                Deadline = DateTimeOffset.UtcNow.AddMinutes(20), Limits = isolation.Limits
            };
            var opened = await sp.GetRequiredService<DockerIsolatedExecutionService>().OpenSessionAsync(
                context, new(image, PinToBaseCommit: true) { CandidateSourceOnly = true }, ct);
            if (!opened.Decision.IsAllowed || opened.Session is null) return opened.Decision.ReasonCode;
            await using var container = opened.Session;
            var runner = new VerificationStageRunner(container, new(), source.JobId, null);
            var restore = await StageAsync("restore", NodeArtifactVerificationCommands.Restore());
            if (!VerificationStageRunner.Succeeded(restore)) return "OfflineNpmRestoreFailed";
            var tests = await StageAsync("test", ["npm", "test"]);
            var tap = tests.Stdout.IndexOf("TAP version 13", StringComparison.Ordinal);
            var count = 0;
            var evidence = tap >= 0 && TestEvidence.TryAcceptNodeTap(Encoding.UTF8.GetBytes(tests.Stdout[tap..]), out count);
            if (evidence) check = check with { TestCount = count };
            var build = await StageAsync("build", ["npm", "run", "build"]);
            if (!VerificationStageRunner.Succeeded(tests)) return "NodeTestsFailed";
            if (!evidence) return "NodeTestEvidenceMissing";
            return VerificationStageRunner.Succeeded(build) ? null : "NodeBuildFailed";

            async Task<IsolatedCommandResult> StageAsync(string stage, string[] args)
            {
                check = check with { Stage = stage };
                if (!await UpdateAsync(ct)) throw new InvalidOperationException("Candidate was replaced before stage execution.");
                var r = await runner.RunAsync(stage, args, ct);
                var command = runner.Receipt.Commands[^1];
                check = check with { ImageId = runner.Receipt.VerificationImageId, Stages = [..check.Stages,
                    new CandidateCheckStage(stage, r.ExitCode, VerificationStageRunner.Succeeded(r), command.OutputHash)] };
                return r;
            }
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

    private static bool IsForge(string kind) => WorkerJobTypes.TryResolveWorkerType(kind, out var type) && type == CodexFlow.Core.Protocols.WorkerType.Forge;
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
