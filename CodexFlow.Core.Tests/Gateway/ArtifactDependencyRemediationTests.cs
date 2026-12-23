// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using CodexFlow.Application.Jobs;
using CodexFlow.Contracts;
using CodexFlow.Core.Abstractions;
using CodexFlow.Core.Agents;
using CodexFlow.Core.Execution;
using CodexFlow.Core.Models;
using CodexFlow.Core.Planning.Artifacts;
using CodexFlow.Core.Services;
using CodexFlow.Domain.Chat;
using CodexFlow.Domain.Jobs;
using CodexFlow.Orchestration.Hosting;
using CodexFlow.Orchestration.Persistence;
using CodexFlow.Services.ArtifactAudit;
using CodexFlow.Services.Background;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace CodexFlow.Core.Tests.Gateway;

public sealed class ArtifactDependencyRemediationTests
{
    private const string PackageManifest = """{"name":"repair-test","dependencies":{"picocolors":"~1.1.0"}}""";
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public void AcceptsOnlyTheSelectedDirectPatchAndAnUnchangedDependencyGraph()
    {
        var target = NpmArtifactRepair.GetCandidate(FailedReceipt(new ForgeArtifactManifest()));
        Assert.NotNull(target);
        var repair = NpmArtifactRepair.Bind(target!, PackageManifest, Lockfile("1.1.0"));
        Assert.NotNull(repair);
        Assert.True(repair!.AcceptsOutput(Lockfile("1.1.0"), Lockfile("1.1.1")));
        Assert.False(repair.AcceptsOutput(Lockfile("1.1.0"), Lockfile("1.1.0")));
        Assert.False(repair.AcceptsOutput(Lockfile("1.1.0"), Lockfile("1.1.2")));
        Assert.False(repair.AcceptsOutput(Lockfile("1.1.0"), Lockfile("1.1.1", "https://example.invalid")));
        Assert.False(repair.AcceptsOutput(Lockfile("1.1.0"),
            Lockfile("1.1.1").Replace("\"picocolors\":\"~1.1.0\"", "\"picocolors\":\"^1.1.0\"", StringComparison.Ordinal)));
        Assert.Null(NpmArtifactRepair.Bind(target!, PackageManifest.Replace("~1.1.0", "1.1.0", StringComparison.Ordinal), Lockfile("1.1.0")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ApprovalMissing")]
    [InlineData("FileScopeDenied")]
    [InlineData("PackageNeedsReview")]
    public async Task DispatchesOrRecordsTheReasonOnceAndStopsAfterFailingReverification(string? expectedReason)
    {
        var dir = Directory.CreateTempSubdirectory("codexflow-artifact-repair-");
        try
        {
            const string sessionId = "session";
            const string userId = "owner";
            const string taskId = "T1";
            var root = dir.FullName;
            await GitAsync(root, "init", "-q");
            await File.WriteAllTextAsync(Path.Combine(root, "package.json"), PackageManifest, Ct);
            await File.WriteAllTextAsync(Path.Combine(root, "package-lock.json"), Lockfile("1.1.0"), Ct);
            await GitAsync(root, "add", "--", "package.json", "package-lock.json");
            await GitAsync(root, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-qm", "Seed isolated artifact");
            var sha = await GitAsync(root, "rev-parse", "HEAD");

            var task = new CodexTask { Id = taskId, Title = "更新锁文件" };
            task.Outputs.Add("package-lock.json");
            if (expectedReason == "FileScopeDenied")
                task.ForbiddenPaths = ["./package-lock.json"];
            var plan = new PlanArtifact
            {
                SessionId = sessionId, Markdown = "# Upgrade a dependency", Status = PlanArtifactStatus.ReadyToExecute
            };
            plan.Tasks.Add(task);
            var planHash = PlanArtifactSupport.ComputeMarkdownHash(plan.Markdown);
            plan.Approval = new PlanApprovalRecord
            {
                ApprovedByUserId = userId, ApprovedPlanVersion = plan.Version, ApprovedMarkdownHash = planHash,
                AllowsCompatibleDependencyRemediation = expectedReason != "ApprovalMissing"
            };
            var plans = new InMemoryPlanArtifactStore();
            await plans.SaveAsync(plan, Ct);
            await plans.SetCurrentAsync(sessionId, plan.Id, Ct);

            var source = new BackgroundJob { JobId = "source-forge", JobType = "ForgeWorker", TaskId = taskId,
                SessionId = sessionId, Status = BackgroundJobStatus.Completed };
            var manifest = new ForgeArtifactManifest
            {
                JobId = source.JobId, ArtifactId = "source", TaskId = taskId, UserId = userId, SessionId = sessionId, Attempt = source.Attempt,
                PlanArtifactId = plan.Id, PlanVersion = plan.Version, PlanHash = planHash, RequiredTaskIds = [taskId],
                RepositoryIdentity = (await new GitArtifactInspector().GetRepositoryIdentityAsync(root, Ct))!,
                WorktreePath = root, BaseCommit = sha, HeadCommit = sha,
                CreatedAtUtc = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.FromHours(3))
            };
            var receipt = FailedReceipt(manifest);
            if (expectedReason == "PackageNeedsReview")
                receipt = receipt with { Audit = receipt.Audit with
                    { Remediation = [receipt.Audit.Remediation[0] with { MinimumFixedVersion = "2.0.0" }] } };
            var record = ArtifactVerificationRecord.Create(receipt);
            source.PayloadJson = OrchestrationPayloadJson.Write(("planArtifactId", plan.Id), ("planVersion", plan.Version),
                ("planHash", planHash), ("mainWorkspacePath", root));
            source.ResultPayloadJson = ArtifactVerificationRecord.Attach(
                OrchestrationPayloadJson.Write(("artifactManifest", manifest)), record.Serialize());
            var rows = new Dictionary<string, BackgroundJob> { [source.JobId] = source };
            var jobs = new Mock<IJobStore>();
            jobs.Setup(store => store.FindAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string id, CancellationToken _) => rows.GetValueOrDefault(id));
            jobs.Setup(store => store.CreateAsync(It.IsAny<BackgroundJob>(), It.IsAny<JobCheckpoint>(),
                    It.IsAny<OutboxEvent>(), It.IsAny<CancellationToken>()))
                .Callback((BackgroundJob job, JobCheckpoint _, OutboxEvent _, CancellationToken _) => rows.Add(job.JobId, job))
                .Returns(Task.CompletedTask);
            var workerJobs = new Mock<IWorkerJobStore>();
            workerJobs.Setup(store => store.ReadSessionJobsAsync(sessionId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => (IReadOnlyList<BackgroundJob>)rows.Values.ToArray());
            var deferrals = new List<OutboxEvent>();
            var announcements = new List<IvilsonChatMessage>();
            workerJobs.Setup(store => store.TryRecordArtifactVerificationAsync(It.IsAny<BackgroundJob>(), It.IsAny<string>(),
                    It.IsAny<OutboxEvent>(), It.IsAny<IvilsonChatMessage>(), userId, It.IsAny<CancellationToken>()))
                .ReturnsAsync((BackgroundJob expected, string result, OutboxEvent entry, IvilsonChatMessage message, string _, CancellationToken _) =>
                {
                    deferrals.Add(entry);
                    announcements.Add(message);
                    expected.ResultPayloadJson = result;
                    return new ArtifactVerificationWriteResult(true, true);
                });
            var outcomes = new Mock<IJobOutcomeStore>();
            outcomes.Setup(store => store.FindAnnouncementConversationAsync(sessionId, userId, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync("main");
            var chat = new Mock<IGatewayChatStore>();
            chat.Setup(store => store.GetSession(sessionId)).ReturnsAsync(new IvilsonSession
                { Id = sessionId, UserId = userId, WorkspacePath = root });
            var isolated = new Mock<IIsolatedExecutionService>();
            isolated.SetupGet(service => service.ActiveBackend).Returns(ExecutionBackend.Docker);
            var queue = new ArtifactDependencyRemediationJobs(jobs.Object, workerJobs.Object, plans, chat.Object,
                Mock.Of<ISessionStore>(), isolated.Object,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Execution:Backend"] = "Docker" }).Build(),
                Mock.Of<IBackgroundJobSignal>(), Mock.Of<IOutboxSignal>(), outcomes.Object);
            var verified = new OutboxEvent
            {
                JobId = source.JobId, SessionId = sessionId, EventType = ArtifactVerificationRecord.EventType, Payload = record.Serialize()
            };

            Assert.False(await queue.OnVerificationRecordedAsync(new OutboxEvent
            {
                JobId = source.JobId, SessionId = "other", EventType = verified.EventType, Payload = verified.Payload
            }, Ct));
            Assert.Empty(deferrals);
            if (expectedReason is not null)
            {
                Assert.False(await queue.OnVerificationRecordedAsync(verified, Ct));
                Assert.False(await queue.OnVerificationRecordedAsync(verified, Ct));
                Assert.Single(rows);
                var savedDeferral = Assert.IsType<ArtifactVerificationRecord>(ArtifactVerificationRecord.Read(source.ResultPayloadJson));
                Assert.Equal(expectedReason, savedDeferral.RemediationDeferredReason);
                Assert.Equal(record.Fingerprint, savedDeferral.Fingerprint);
                Assert.Equal(ArtifactVerificationRecord.RemediationDeferredEventType, Assert.Single(deferrals).EventType);
                var notice = Assert.Single(announcements);
                Assert.Equal("main", notice.ConversationId);
                Assert.Contains(ArtifactVerificationRecord.DescribeRemediationDeferral(expectedReason), notice.AiContent);
                Assert.Contains(ArtifactVerificationRecord.DescribeRemediationDeferral(expectedReason), savedDeferral.ToDto().Summary);
                return;
            }
            Assert.Contains(NpmArtifactRepair.LockfilePath, TaskFileScopeGuard.BuildTaskFileScope(task, root).DeclaredOutputFiles);
            Assert.True(ArtifactDependencyRemediationJobs.MatchesApprovedPlan(await plans.GetCurrentAsync(sessionId, Ct), manifest));
            var saved = Assert.IsType<ArtifactVerificationRecord>(ArtifactVerificationRecord.Read(source.ResultPayloadJson));
            Assert.Equal(record.Fingerprint, WorkerProjectionHelpers.ParseJson(verified.Payload)?.Value<string>("fingerprint"));
            Assert.Equal(record.Fingerprint, saved.Fingerprint);
            Assert.NotNull(NpmArtifactRepair.GetCandidate(saved.Receipt));
            var savedManifest = Assert.IsType<ForgeArtifactManifest>(ForgeArtifactManifestFactory.ParseManifest(source.ResultPayloadJson));
            Assert.Equal(manifest.CreatedAtUtc.Offset, savedManifest.CreatedAtUtc.Offset);
            Assert.Equal(saved.Receipt.ManifestHash, ArtifactQualityGate.ComputeManifestHash(savedManifest));
            Assert.Contains(source, ForgeArtifactVerificationService.LatestPlanJobs([source], manifest));
            var inspector = new GitArtifactInspector();
            var repository = await ForgeArtifactVerificationService.ResolveAuthorizedRepositoryAsync(root, null, source.PayloadJson, inspector, Ct);
            Assert.NotNull(repository);
            Assert.NotNull(NpmArtifactRepair.Bind(NpmArtifactRepair.GetCandidate(saved.Receipt)!,
                await inspector.TryReadRegularFileAtCommitAsync(repository!, sha, "package.json", Ct),
                await inspector.TryReadRegularFileAtCommitAsync(repository!, sha, "package-lock.json", Ct)));
            Assert.True(await queue.OnVerificationRecordedAsync(verified, Ct));
            Assert.False(await queue.OnVerificationRecordedAsync(verified, Ct));

            var repair = Assert.Single(rows.Values, job => job.JobType == ArtifactDependencyRemediationJobs.RepairType);
            Assert.NotNull(await queue.ResolveForJobAsync(repair, repair.JobType, Ct));
            repair.Status = BackgroundJobStatus.Cancelled;
            Assert.False(await queue.OnRepairCompletedAsync(repair.JobId, Ct));
            await File.WriteAllTextAsync(Path.Combine(root, "package-lock.json"), Lockfile("1.1.1"), Ct);
            await GitAsync(root, "add", "--", "package-lock.json");
            await GitAsync(root, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-qm", "Apply fixture patch");
            var repairedManifest = manifest with
            {
                JobId = repair.JobId, TaskId = repair.TaskId!, ArtifactId = "new-commit", Attempt = repair.Attempt,
                HeadCommit = await GitAsync(root, "rev-parse", "HEAD")
            };
            repair.Status = BackgroundJobStatus.Completed;
            repair.ResultPayloadJson = OrchestrationPayloadJson.Write(("artifactManifest", repairedManifest));
            Assert.True(await queue.OnRepairCompletedAsync(repair.JobId, Ct));
            Assert.False(await queue.OnRepairCompletedAsync(repair.JobId, Ct));
            var reverify = Assert.Single(rows.Values, job => job.JobType == ArtifactDependencyRemediationJobs.ReverifyType);
            var failed = FailedReceipt(repairedManifest);
            var verifier = new Mock<IForgeArtifactVerificationService>();
            verifier.Setup(service => service.VerifyAsync(userId, new VerifyForgeArtifactRequest(sessionId, repair.JobId),
                It.IsAny<CancellationToken>())).ReturnsAsync(failed);
            await using var services = new ServiceCollection().AddSingleton(queue).AddSingleton(verifier.Object).BuildServiceProvider();
            var result = await ArtifactDependencyRepairExecutor.ReverifyAsync(services, reverify, Ct);
            Assert.False(WorkerProjectionHelpers.ParseJson(result)!.Value<bool>("success"));
            var supplementalRecord = ArtifactVerificationRecord.Create(failed);
            repair.ResultPayloadJson = ArtifactVerificationRecord.Attach(repair.ResultPayloadJson, supplementalRecord.Serialize());
            Assert.False(await queue.OnVerificationRecordedAsync(new OutboxEvent
            {
                JobId = repair.JobId, SessionId = sessionId, EventType = ArtifactVerificationRecord.EventType,
                Payload = supplementalRecord.Serialize()
            }, Ct));
            Assert.Equal(3, rows.Count);

            plan.Approval.AllowsCompatibleDependencyRemediation = false;
            await plans.SaveAsync(plan, Ct);
            Assert.Null(await queue.ResolveForJobAsync(repair, repair.JobType, Ct));
        }
        finally
        {
            foreach (var file in dir.EnumerateFiles("*", SearchOption.AllDirectories))
                if (file.IsReadOnly) file.IsReadOnly = false;
            dir.Delete(recursive: true);
        }
    }

    private static ForgeArtifactVerificationReceipt FailedReceipt(ForgeArtifactManifest manifest) => new()
    {
        Manifest = manifest, ManifestHash = ArtifactQualityGate.ComputeManifestHash(manifest),
        IdentityVerified = true, BuildPassed = true, TestsPassed = true, FailureCode = "SecurityGateNotPassed",
        CompletedAtUtc = DateTimeOffset.UtcNow,
        Audit = new ArtifactAuditResult
        {
            State = ArtifactAuditState.Fail, ReasonCode = ArtifactAuditReasons.VulnerableHigh,
            Layers = [new() { Name = "secrets", State = ArtifactAuditState.Pass },
                      new() { Name = "dependencies", State = ArtifactAuditState.Fail }],
            Remediation = [new ArtifactDependencyRemediation
            {
                Ecosystem = "npm", Package = "picocolors", CurrentVersion = "1.1.0", MinimumFixedVersion = "1.1.1",
                Action = "UpgradeToAtLeast", HighestSeverity = "High", Projects = ["package-lock.json"]
            }]
        }
    };

    private static string Lockfile(string version, string registry = "https://registry.npmjs.org") =>
        $$$$"""{"lockfileVersion":3,"packages":{"":{"dependencies":{"picocolors":"~1.1.0"}},"node_modules/picocolors":{"version":"{{{{version}}}}","resolved":"{{{{registry}}}}/picocolors/-/picocolors-{{{{version}}}}.tgz","integrity":"sha512-{{{{Convert.ToBase64String(new byte[64])}}}}"}}}""";

    private static async Task<string> GitAsync(string root, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = root, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        using var git = Process.Start(info)!;
        var output = git.StandardOutput.ReadToEndAsync(Ct);
        var error = git.StandardError.ReadToEndAsync(Ct);
        await git.WaitForExitAsync(Ct);
        Assert.True(git.ExitCode == 0, await error);
        return (await output).Trim();
    }
}
