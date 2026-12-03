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

    private async Task SetupAsync(string failure = "")
    {
        var repo = Directory.CreateDirectory(Path.Combine(root, "repository")).FullName;
        var retained = Path.Combine(root, "retained");
        void Git(params string[] args)
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = repo, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!;
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
        }
        Git("init", "-q");
        Git("-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "--allow-empty", "-qm", "fixture");
        Git("worktree", "add", "--detach", retained);
        var headRef = File.ReadAllText(Path.Combine(repo, ".git", "HEAD")).Trim()["ref: ".Length..];
        var commit = File.ReadAllText(Path.Combine(repo, ".git", headRef)).Trim();
        request = new("session", "job", 2, commit);
        originalResult = JsonSerializer.Serialize(new { worktreeRetained = true, commitHash = commit, worktreePath = retained, manualRetryCount = 3 });
        var collection = new ServiceCollection().AddLogging().AddTestSqliteStorage(Path.Combine(root, "state.db"));
        collection.Configure<IsolationOptions>(o => {
            o.NpmCacheHostPath = failure == "cache" ? null : Directory.CreateDirectory(Path.Combine(root, "npm-cache")).FullName;
            o.StagingRoot = Path.Combine(root, "staging");
        });
        docker.Failure = failure;
        collection.AddSingleton<IDockerCli>(docker).AddSingleton<DockerIsolatedExecutionService>();
        services = collection.BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<JobDbContext>();
        await db.Database.MigrateAsync();
        db.Sessions.Add(new IvilsonSession { Id = "session", UserId = "owner", WorkspacePath = repo });
        db.BackgroundJobs.Add(new BackgroundJob {
            JobId = "job", TaskId = "T4", SessionId = "session", JobType = "ForgeWorker", Attempt = 2,
            Status = BackgroundJobStatus.Failed, ErrorMessage = "worker blocked", ResultPayloadJson = originalResult,
            PayloadJson = JsonSerializer.Serialize(new { taskBaseCommit = commit, userId = "owner", sessionId = "session", taskId = "T4" })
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
        internal int Creates;
        internal bool WaitForRestore;
        internal readonly TaskCompletionSource Restoring = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
                Assert.Contains(args, a => a.EndsWith(":/npm-cache:ro", StringComparison.Ordinal));
                Creates++;
                stdout = "test-container";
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
            return new(code, stdout, "", false, false, false);
        }
    }
}
