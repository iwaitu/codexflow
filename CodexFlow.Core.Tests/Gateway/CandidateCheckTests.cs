using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodexFlow.Application.Jobs;
using CodexFlow.Application.Jobs.Dtos;
using CodexFlow.Contracts;
using CodexFlow.Core.Execution;
using CodexFlow.Core.Tests.Execution;
using CodexFlow.Domain.Chat;
using CodexFlow.Domain.Jobs;
using CodexFlow.Orchestration.Jobs;
using CodexFlow.Services.Background;
using CodexFlow.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace CodexFlow.Core.Tests.Gateway;

public sealed class CandidateCheckTests : IDisposable
{
    private readonly string root = IsolationTestSupport.NewTempDir("candidate-check");
    private readonly ScenarioDocker docker = new();
    private ServiceProvider services = null!;
    private CandidateCheckService service = null!;
    private CandidateCheckRequest request = null!;
    private string originalResult = null!;

    [Fact]
    public async Task RecoveryReusesOneOperationAndRejectsLateWritesAndOtherSessions()
    {
        await SetupAsync();
        var job = await ReadAsync();
        var store = services.GetRequiredService<ICandidateCheckStore>();
        var seed = JsonNode.Parse(originalResult)!.AsObject();
        seed["candidateCheck"] = JsonSerializer.SerializeToNode(new CandidateCheckReceipt(
            "old-operation", request.ExpectedAttempt, request.ExpectedCommit, "working", "test", [], null, null,
            DateTimeOffset.UtcNow, null), CandidateCheckJson.Default.CandidateCheckReceipt);
        seed["candidateCheck"]!["owner"] = "old-owner";
        Assert.True(await store.CompareExchangeAsync(job, seed.ToJsonString(), default));
        var oldOwnerJob = await ReadAsync();
        await service.StartAsync(default);
        await service.StartAsync(default);
        var recovered = await ProjectAsync();
        Assert.Equal("interrupted", recovered.Status);
        Assert.Equal("old-operation", recovered.OperationId);
        Assert.Equal("test", recovered.Stage);
        Assert.Empty(await store.ReadWorkingIdsAsync(default));
        Assert.Equal(404, (await service.RequestAsync("someone-else", request, default)).Status);
        Assert.Equal(404, (await service.RequestAsync("owner", request with { SessionId = "elsewhere" }, default)).Status);
        Assert.Equal(409, (await service.RequestAsync("owner", request with { ExpectedAttempt = 1 }, default)).Status);
        Assert.Equal(409, (await service.RequestAsync("owner", request with { ExpectedCommit = new string('c', 40) }, default)).Status);

        docker.WaitForRestore = true;
        var retry = request with { ExpectedOperationId = recovered.OperationId };
        var results = await Task.WhenAll(service.RequestAsync("owner", retry, default), service.RequestAsync("owner", retry, default));
        var accepted = Assert.Single(results.Select(x => x.Check!.OperationId).Distinct());
        Assert.NotEqual("old-operation", accepted);
        await docker.Restoring.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("restore", (await ProjectAsync()).Stage);
        Assert.False(await store.CompareExchangeAsync(oldOwnerJob, originalResult, default));
        docker.Continue.TrySetResult();
        await service.StopAsync(default);
        var passed = await ProjectAsync();
        Assert.Equal(accepted, passed.OperationId);
        Assert.Equal("passed", passed.Status);
        Assert.Equal(2, passed.TestCount);
        Assert.Equal(new[] { "restore", "test", "build" }, passed.Stages.Select(s => s.Name));
        Assert.All(passed.Stages, s => { Assert.True(s.Passed); Assert.Equal(64, s.OutputSha256.Length); });
        Assert.Equal(accepted, (await service.RequestAsync("owner", request, default)).Check!.OperationId);
        Assert.Equal(1, docker.Creates);
        var finalJob = await ReadAsync();
        Assert.Equal(BackgroundJobStatus.Failed, finalJob.Status);
        Assert.Equal("worker blocked", finalJob.ErrorMessage);
        Assert.Equal(2, finalJob.Attempt);
        var final = JsonNode.Parse(finalJob.ResultPayloadJson!)!.AsObject();
        final.Remove("candidateCheck");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(originalResult), final));
    }

    [Theory]
    [InlineData("cache", "OfflineNpmCacheUnavailable", 0)]
    [InlineData("image", "ImageUnavailable", 0)]
    [InlineData("restore", "OfflineNpmRestoreFailed", 1)]
    [InlineData("test", "NodeTestsFailed", 3)]
    [InlineData("no-evidence", "NodeTestEvidenceMissing", 3)]
    [InlineData("build", "NodeBuildFailed", 3)]
    public async Task RecordsEnvironmentalAndCommandFailures(string failure, string reason, int stages)
    {
        await SetupAsync(failure);
        Assert.Equal(200, (await service.RequestAsync("owner", request, default)).Status);
        await service.StopAsync(default);
        var receipt = await ProjectAsync();
        Assert.Equal("failed", receipt.Status);
        Assert.Equal(reason, receipt.Reason, ignoreCase: true);
        Assert.Equal(stages, receipt.Stages.Length);
        var replay = await service.RequestAsync("owner", request, default);
        Assert.Equal(receipt.OperationId, replay.Check!.OperationId);
        Assert.Equal(BackgroundJobStatus.Failed, (await ReadAsync()).Status);
    }

    [Fact]
    public async Task ReplacedAttemptCannotBeOverwrittenByLateCompletion()
    {
        await SetupAsync();
        docker.WaitForRestore = true;
        await service.RequestAsync("owner", request, default);
        await docker.Restoring.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var connection = services.GetRequiredService<SqliteConnectionFactory>().Open();
        using var change = connection.CreateCommand();
        change.CommandText = "UPDATE BackgroundJobs SET Attempt=3,ResultPayloadJson='{}' WHERE JobId='job'";
        Assert.Equal(1, change.ExecuteNonQuery());
        docker.Continue.TrySetResult();
        await service.StopAsync(default);
        Assert.Equal("{}", (await ReadAsync()).ResultPayloadJson);
        Assert.Equal(409, (await service.RequestAsync("owner", request, default)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandaloneForgeJob_WithEmptyTaskId_PassesDotNetCandidateCheckAndPreservesFailedJob(bool usePrivateAliasOnMac)
    {
        await SetupAsync(
            projectKind: "dotnet",
            taskId: "",
            includePayloadTaskId: false,
            usePrivateAliasOnMac: usePrivateAliasOnMac);
        docker.ExpectedCacheMountSuffix = ":/restore-cache:ro";
        docker.UnexpectedCacheMountSuffix = ":/npm-cache:ro";

        var response = await service.RequestAsync("owner", request, default);
        Assert.Equal(200, response.Status);
        await service.StopAsync(default);

        var receipt = await ProjectAsync();
        Assert.Equal("passed", receipt.Status);
        Assert.Null(receipt.Reason);
        Assert.Equal(3, receipt.TestCount);
        Assert.Equal(new[] { "restore", "build", "test" }, receipt.Stages.Select(s => s.Name));
        Assert.All(receipt.Stages, s =>
        {
            Assert.True(s.Passed);
            Assert.Equal(0, s.ExitCode);
            Assert.Equal(64, s.OutputSha256.Length);
        });

        var finalJob = await ReadAsync();
        Assert.Equal(BackgroundJobStatus.Failed, finalJob.Status);
        Assert.Equal("worker blocked", finalJob.ErrorMessage);
        Assert.Equal(string.Empty, finalJob.TaskId);
        Assert.Equal(2, finalJob.Attempt);
    }

    [Fact]
    public async Task RejectsMismatchedTaskIdentityAndUnregisteredOrLinkedWorktrees()
    {
        // Planned job missing payload.taskId -> 409
        await SetupAsync(projectKind: "dotnet", taskId: "T4", includePayloadTaskId: false);
        Assert.Equal(409, (await service.RequestAsync("owner", request, default)).Status);
        Dispose();

        // Planned job with mismatched payload.taskId -> 409
        await SetupAsync(projectKind: "dotnet", taskId: "T4", includePayloadTaskId: true, payloadTaskIdOverride: "T5");
        Assert.Equal(409, (await service.RequestAsync("owner", request, default)).Status);
        Dispose();

        // Standalone job with unexpected payload.taskId -> 409
        await SetupAsync(projectKind: "dotnet", taskId: "", includePayloadTaskId: true, payloadTaskIdOverride: "T4");
        Assert.Equal(409, (await service.RequestAsync("owner", request, default)).Status);
        Dispose();

        // Unregistered directory as worktreePath -> 409
        var unregistered = Directory.CreateDirectory(Path.Combine(root, "unregistered")).FullName;
        await SetupAsync(projectKind: "dotnet", taskId: "", includePayloadTaskId: false, retainedPathOverride: unregistered);
        Assert.Equal(409, (await service.RequestAsync("owner", request, default)).Status);
        Dispose();

        // Symlink to another directory or to the registered worktree -> 409
        await SetupAsync(projectKind: "dotnet", taskId: "", includePayloadTaskId: false);
        var otherDir = Directory.CreateDirectory(Path.Combine(root, "other-target")).FullName;
        var symlinkOther = Path.Combine(root, "symlink-other");
        var symlinkRetained = Path.Combine(root, "symlink-retained");
        var retainedReal = JsonNode.Parse(originalResult)!["worktreePath"]!.GetValue<string>();
        var canSymlink = false;
        try
        {
            Directory.CreateSymbolicLink(symlinkOther, otherDir);
            Directory.CreateSymbolicLink(symlinkRetained, retainedReal);
            canSymlink = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }
        if (canSymlink)
        {
            using var conn = services.GetRequiredService<SqliteConnectionFactory>().Open();
            foreach (var linkPath in new[] { symlinkOther, symlinkRetained })
            {
                var updatedResult = JsonNode.Parse(originalResult)!.AsObject();
                updatedResult["worktreePath"] = linkPath;
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE BackgroundJobs SET ResultPayloadJson=$json WHERE JobId='job'";
                cmd.Parameters.AddWithValue("$json", updatedResult.ToJsonString());
                Assert.Equal(1, cmd.ExecuteNonQuery());
                Assert.Equal(409, (await service.RequestAsync("owner", request, default)).Status);
            }
        }
        Dispose();

        // Commit not descended from taskBaseCommit -> 409
        await SetupAsync(projectKind: "dotnet", taskId: "", includePayloadTaskId: false, nonAncestorCommit: true);
        Assert.Equal(409, (await service.RequestAsync("owner", request, default)).Status);
    }

    [Theory]
    [InlineData("dotnet-no-cache-restore", "OfflineNuGetCacheUnavailable", 1, false)]
    [InlineData("dotnet-missing-cache-path", "OfflineNuGetCacheUnavailable", 0, false)]
    [InlineData("dotnet-restore", "ArtifactRestoreFailed", 1, true)]
    [InlineData("dotnet-build", "ArtifactBuildFailed", 2, true)]
    [InlineData("dotnet-test", "ArtifactTestsFailed", 3, true)]
    [InlineData("dotnet-no-evidence", "ArtifactTestEvidenceMissing", 3, true)]
    [InlineData("dotnet-invalid-evidence", "ArtifactTestEvidenceInvalid", 3, true)]
    public async Task DotNetCandidateCheck_RecordsEnvironmentalAndVerificationFailures(
        string failure, string reason, int stages, bool configureValidNuGetCache)
    {
        await SetupAsync(
            failure: failure,
            projectKind: "dotnet",
            taskId: "",
            includePayloadTaskId: false,
            configureNuGetCache: configureValidNuGetCache);
        docker.ExpectedCacheMountSuffix = configureValidNuGetCache ? ":/restore-cache:ro" : null;
        docker.UnexpectedCacheMountSuffix = ":/npm-cache:ro";

        Assert.Equal(200, (await service.RequestAsync("owner", request, default)).Status);
        await service.StopAsync(default);
        var receipt = await ProjectAsync();
        Assert.Equal("failed", receipt.Status);
        Assert.Equal(reason, receipt.Reason);
        Assert.Equal(stages, receipt.Stages.Length);
    }

    [Fact]
    public async Task MixedRepository_DotNetOnlyChange_RunsDotNetVerification()
    {
        await SetupAsync(projectKind: "mixed-dotnet-change", taskId: "", includePayloadTaskId: false);
        docker.ExpectedCacheMountSuffix = ":/restore-cache:ro";
        docker.UnexpectedCacheMountSuffix = ":/npm-cache:ro";

        Assert.Equal(200, (await service.RequestAsync("owner", request, default)).Status);
        await service.StopAsync(default);
        var receipt = await ProjectAsync();
        Assert.Equal("passed", receipt.Status);
        Assert.Equal(new[] { "restore", "build", "test" }, receipt.Stages.Select(s => s.Name));
        Assert.Equal(3, receipt.TestCount);
    }

    [Fact]
    public async Task UnsupportedProjectType_ReportsClearReasonWithoutOpeningContainer()
    {
        await SetupAsync(projectKind: "unsupported", taskId: "", includePayloadTaskId: false);
        Assert.Equal(200, (await service.RequestAsync("owner", request, default)).Status);
        await service.StopAsync(default);
        var receipt = await ProjectAsync();
        Assert.Equal("failed", receipt.Status);
        Assert.Equal("UnsupportedCandidateProjectType", receipt.Reason);
        Assert.Empty(receipt.Stages);
        Assert.Equal(0, docker.Creates);
    }

    private async Task SetupAsync(
        string failure = "",
        string projectKind = "node",
        string? taskId = "T4",
        bool includePayloadTaskId = true,
        string? payloadTaskIdOverride = null,
        string? retainedPathOverride = null,
        bool configureNuGetCache = true,
        bool usePrivateAliasOnMac = false,
        bool nonAncestorCommit = false)
    {
        var caseRoot = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
        var repo = Directory.CreateDirectory(Path.Combine(caseRoot, "repository")).FullName;
        var retained = Path.Combine(caseRoot, "retained");
        void Git(string workingDir, params string[] args)
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = workingDir, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!;
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
        }
        string GitOutput(string workingDir, params string[] args)
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = workingDir, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!;
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, stderr);
            return stdout.Trim();
        }
        Git(repo, "init", "-q");
        Git(repo, "config", "user.name", "Test");
        Git(repo, "config", "user.email", "test@example.invalid");
        if (projectKind == "node")
        {
            await File.WriteAllTextAsync(Path.Combine(repo, "package.json"), """{"name":"fixture","version":"1.0.0"}""");
        }
        else if (projectKind == "dotnet")
        {
            await File.WriteAllTextAsync(Path.Combine(repo, "App.csproj"), """<Project Sdk="Microsoft.NET.Sdk"></Project>""");
            await File.WriteAllTextAsync(Path.Combine(repo, "Directory.Packages.props"), """<Project><ItemGroup><PackageVersion Include="Foo" Version="1.0.0" /></ItemGroup></Project>""");
        }
        else if (projectKind == "mixed-dotnet-change")
        {
            await File.WriteAllTextAsync(Path.Combine(repo, "package.json"), """{"name":"fixture","version":"1.0.0"}""");
            await File.WriteAllTextAsync(Path.Combine(repo, "App.csproj"), """<Project Sdk="Microsoft.NET.Sdk"></Project>""");
            await File.WriteAllTextAsync(Path.Combine(repo, "Directory.Packages.props"), """<Project><ItemGroup><PackageVersion Include="Foo" Version="1.0.0" /></ItemGroup></Project>""");
        }
        else
        {
            await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "# empty");
        }
        Git(repo, "add", ".");
        Git(repo, "commit", "-qm", "fixture");
        var baseline = GitOutput(repo, "rev-parse", "HEAD");
        Git(repo, "worktree", "add", "--detach", retained);

        var commit = baseline;
        if (projectKind is "dotnet" or "mixed-dotnet-change")
        {
            await File.WriteAllTextAsync(Path.Combine(retained, "Directory.Packages.props"), """<Project><ItemGroup><PackageVersion Include="Foo" Version="1.0.1" /></ItemGroup></Project>""");
            Git(retained, "add", "Directory.Packages.props");
            Git(retained, "commit", "-qm", "upgrade nuget package");
            commit = GitOutput(retained, "rev-parse", "HEAD");
        }

        if (nonAncestorCommit)
        {
            Git(repo, "checkout", "--orphan", "unrelated");
            await File.WriteAllTextAsync(Path.Combine(repo, "unrelated.txt"), "unrelated");
            Git(repo, "add", ".");
            Git(repo, "commit", "-qm", "unrelated");
            baseline = GitOutput(repo, "rev-parse", "HEAD");
        }

        var recordedWorktreePath = retainedPathOverride ?? retained;
        if (usePrivateAliasOnMac && OperatingSystem.IsMacOS())
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(recordedWorktreePath));
            if (full.StartsWith("/var/", StringComparison.Ordinal) || full.StartsWith("/tmp/", StringComparison.Ordinal))
            {
                recordedWorktreePath = "/private" + full;
            }
        }

        request = new("session", "job", 2, commit);
        originalResult = JsonSerializer.Serialize(new
        {
            worktreeRetained = true,
            commitHash = commit,
            worktreePath = recordedWorktreePath,
            manualRetryCount = 3,
            failureContext = new { attempt = 2 }
        });
        var payloadObj = new JsonObject
        {
            ["taskBaseCommit"] = baseline,
            ["userId"] = "owner",
            ["sessionId"] = "session"
        };
        if (includePayloadTaskId)
        {
            payloadObj["taskId"] = payloadTaskIdOverride ?? taskId;
        }

        var collection = new ServiceCollection().AddLogging().AddTestSqliteStorage(Path.Combine(caseRoot, "state.db"));
        collection.Configure<IsolationOptions>(o => {
            o.NpmCacheHostPath = failure == "cache" ? null : Directory.CreateDirectory(Path.Combine(caseRoot, "npm-cache")).FullName;
            o.RestoreCacheHostPath = failure == "dotnet-missing-cache-path"
                ? Path.Combine(caseRoot, "missing-nuget-cache")
                : configureNuGetCache
                    ? Directory.CreateDirectory(Path.Combine(caseRoot, "nuget-cache")).FullName
                    : null;
            o.StagingRoot = Path.Combine(caseRoot, "staging");
        });
        docker.Failure = failure;
        docker.ExpectedCacheMountSuffix = projectKind == "node" ? ":/npm-cache:ro" : null;
        docker.UnexpectedCacheMountSuffix = null;
        docker.Creates = 0;
        docker.ResetSession();
        collection.AddSingleton<IDockerCli>(docker).AddSingleton<DockerIsolatedExecutionService>();
        services = collection.BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
        await db.Database.MigrateAsync();
        db.Sessions.Add(new IvilsonSession { Id = "session", UserId = "owner", WorkspacePath = repo });
        db.BackgroundJobs.Add(new BackgroundJob {
            JobId = "job", TaskId = taskId, SessionId = "session", JobType = "ForgeWorker", Attempt = 2,
            Status = BackgroundJobStatus.Failed, ErrorMessage = "worker blocked", ResultPayloadJson = originalResult,
            PayloadJson = payloadObj.ToJsonString()
        });
        await db.SaveChangesAsync();
        service = new(services.GetRequiredService<IServiceScopeFactory>(), new ConfigurationBuilder().Build(),
            Mock.Of<IHostApplicationLifetime>(), NullLogger<CandidateCheckService>.Instance);
    }

    private async Task<BackgroundJob> ReadAsync() =>
        (await services.GetRequiredService<IWorkerJobStore>().FindContinuationAsync("job", default))!.Job;

    private async Task<CandidateCheckReceipt> ProjectAsync()
    {
        var snapshot = (await services.GetRequiredService<IJobReadStore>().FindViewAsync("job"))!;
        var view = new BackgroundJobDto();
        CandidateCheckService.Project(view, snapshot);
        Assert.Equal(request.ExpectedCommit, view.CandidateCommit);
        return Assert.IsType<CandidateCheckReceipt>(view.CandidateCheck);
    }

    public void Dispose()
    {
        docker.Continue.TrySetResult();
        if (services is not null)
        {
            using (var connection = services.GetRequiredService<SqliteConnectionFactory>().Open()) SqliteConnection.ClearPool(connection);
            services.Dispose();
        }
        IsolationTestSupport.Cleanup(root);
    }

    private sealed class ScenarioDocker : IDockerCli
    {
        internal string Failure = "";
        internal string? ExpectedCacheMountSuffix = ":/npm-cache:ro";
        internal string? UnexpectedCacheMountSuffix;
        internal int Creates;
        internal bool WaitForRestore;
        private bool dotNetTestRan;
        internal readonly TaskCompletionSource Restoring = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void ResetSession() => dotNetTestRan = false;

        public async Task<DockerRunResult> RunAsync(DockerInvocation call, CancellationToken ct)
        {
            var args = call.Args;
            var code = 0;
            var stdout = "";
            if (args[0] == "version") stdout = "linux";
            if (args[0] == "image") { stdout = "sha256:" + new string('1', 64); code = Failure == "image" ? 1 : 0; }
            if (args[0] == "create")
            {
                Assert.Contains("--pull=never", args);
                Assert.Contains("none", args);
                if (ExpectedCacheMountSuffix is not null)
                    Assert.Contains(args, a => a.EndsWith(ExpectedCacheMountSuffix, StringComparison.Ordinal));
                if (UnexpectedCacheMountSuffix is not null)
                    Assert.DoesNotContain(args, a => a.EndsWith(UnexpectedCacheMountSuffix, StringComparison.Ordinal));
                Creates++;
                stdout = "test-container";
            }
            if (args[0] == "exec" && args.Count >= 6 && args[2] == "tar" && args[3] == "-c" && call.ConsumeStdout is not null)
            {
                using var tar = IsolationTestSupport.GuestTar(builder =>
                {
                    builder.File("workspace/App.csproj", """<Project Sdk="Microsoft.NET.Sdk"></Project>""");
                    if (dotNetTestRan && Failure != "dotnet-no-evidence")
                    {
                        var trx = Failure == "dotnet-invalid-evidence"
                            ? """<TestRun><ResultSummary outcome="Failed"><Counters total="3" executed="3" passed="2" /></ResultSummary></TestRun>"""
                            : """
                              <TestRun>
                                <ResultSummary outcome="Completed">
                                  <Counters total="3" executed="3" passed="3" />
                                </ResultSummary>
                                <Results>
                                  <UnitTestResult executionId="e1" outcome="Passed" />
                                  <UnitTestResult executionId="e2" outcome="Passed" />
                                  <UnitTestResult executionId="e3" outcome="Passed" />
                                </Results>
                              </TestRun>
                              """;
                        builder.File("workspace/.codex-verification-results/test.trx", trx);
                    }
                });
                call.ConsumeStdout(tar);
            }
            if (args[0] == "exec" && args[^1].Contains("npm ci --offline", StringComparison.Ordinal))
            {
                Restoring.TrySetResult();
                if (WaitForRestore) await Continue.Task.WaitAsync(ct);
                code = Failure == "restore" ? 1 : 0;
            }
            if (args[0] == "exec" && args[^1] == "test")
            {
                code = Failure == "test" ? 1 : 0;
                if (Failure != "no-evidence")
                    foreach (var line in new[] { "> npm test", "TAP version 13", "# tests 2", "# pass 2", "# fail 0", "# cancelled 0", "# skipped 0", "# todo 0" })
                        call.OnStdoutLine?.Invoke(line);
            }
            if (args[0] == "exec" && args[^1] == "build" && Failure == "build") code = 1;
            if (args[0] == "exec" && args.Contains("dotnet", StringComparer.Ordinal))
            {
                if (args.Contains("restore", StringComparer.Ordinal) && Failure is "dotnet-restore" or "dotnet-no-cache-restore") code = 1;
                if (args.Contains("build", StringComparer.Ordinal) && Failure == "dotnet-build") code = 1;
                if (args.Contains("test", StringComparer.Ordinal))
                {
                    dotNetTestRan = true;
                    if (Failure == "dotnet-test") code = 1;
                }
            }
            if (args[0] == "exec" && args.Contains(".codex-verification-results", StringComparer.Ordinal) && args.Contains("rm", StringComparer.Ordinal))
            {
                dotNetTestRan = false;
            }
            return new(code, stdout, "", false, false, false);
        }
    }
}
