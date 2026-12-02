// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using CodexFlow.Orchestration.Hosting;
using System.Text.Json;
using System.Xml.Linq;
using CodexFlow.Application.Jobs;
using CodexFlow.Contracts;
using CodexFlow.Core.Execution;
using CodexFlow.Core.Gateway;
using CodexFlow.Core.Services;
using CodexFlow.Domain.Chat;
using CodexFlow.Domain.Jobs;
using CodexFlow.Services.ArtifactAudit;
using CodexFlow.Services.Verification;
using CodexFlow.Core.Abstractions;
using CodexFlow.Core.Planning.Artifacts;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using JsonException = System.Text.Json.JsonException;

namespace CodexFlow.Services.Background;

/// <summary>Loads trusted identity from storage and verifies exclusively through the isolated backend.</summary>
public sealed class ForgeArtifactVerificationService(
    IWorkerJobStore storage, IGatewayChatStore chat, IIsolatedExecutionService execution, IConfiguration configuration, IArtifactAuditService auditService,
    IPlanArtifactStore planStore, ILogger<ForgeArtifactVerificationService>? logger = null, ISessionStore? runtimeSessions = null,
    IDependencyRiskScanService? dependencyScan = null, IEnumerable<IProjectVerifier>? projectVerifiers = null,
    IOptionsMonitor<ExecutionOptions>? executionOptions = null, IJobOutcomeStore? jobOutcomes = null,
    ICodexGateway? gateway = null, IOutboxSignal? outboxSignal = null,
    ArtifactDependencyRemediationJobs? remediationJobs = null)
    : IForgeArtifactVerificationService
{
    private readonly IReadOnlyList<IProjectVerifier> _projectVerifiers =
        (projectVerifiers ?? []).ToArray() is { Length: > 0 } configured ? configured : [new DotNetProjectVerifier()];

    public async Task<ForgeArtifactVerificationReceipt> VerifyAsync(string userId, VerifyForgeArtifactRequest request, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(20));
        try
        {
            var receipt = await VerifyCoreAsync(userId, request, deadline.Token);
            logger?.LogInformation(
                "Artifact verification result for job {JobId}. Failure={FailureCode} Identity={IdentityVerified} Build={BuildPassed} Tests={TestsPassed} TestCount={TestCount} Audit={AuditState} AuditReason={AuditReason} Layers={Layers}",
                request.JobId, receipt.FailureCode, receipt.IdentityVerified, receipt.BuildPassed,
                receipt.TestsPassed, receipt.TestCount, receipt.Audit?.State, receipt.Audit?.ReasonCode,
                receipt.Audit is { } audit ? string.Join(", ", audit.Layers.Select(layer => $"{layer.Name}:{layer.State}:{layer.ReasonCode}")) : null);
            return receipt;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Failed("ArtifactVerificationTimeout"); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Xml.XmlException or
            JsonException or OverflowException or OperationCanceledException or System.ComponentModel.Win32Exception or
            UnauthorizedAccessException or ArgumentException or HttpRequestException or System.Data.Common.DbException)
        {
            logger?.LogWarning(ex, "Artifact verification failed for session {SessionId}, job {JobId}", request.SessionId, request.JobId);
            return Failed("ArtifactVerificationError");
        }
    }

    private async Task<ForgeArtifactVerificationReceipt> VerifyCoreAsync(string userId, VerifyForgeArtifactRequest request, CancellationToken ct)
    {
        var session = await chat.GetSession(request.SessionId);
        if (session is null || session.UserId != userId) return Failed("ArtifactNotFound");
        var jobs = await storage.ReadSessionJobsAsync(request.SessionId, ct);
        var job = jobs.SingleOrDefault(x => x.JobId == request.JobId);
        if (job is null) return Failed("ArtifactNotFound");
        var supplemental = job.JobType == ArtifactDependencyRemediationJobs.RepairType;
        if (!supplemental && (!CodexFlow.Core.Workers.WorkerJobTypes.TryResolveWorkerType(job.JobType, out var type) ||
            type != CodexFlow.Core.Protocols.WorkerType.Forge)) return Failed("ArtifactJobTypeMismatch");
        if (job.Status != BackgroundJobStatus.Completed) return Failed("ArtifactJobNotCompleted");
        var manifest = ForgeArtifactManifestFactory.ParseManifest(job.ResultPayloadJson);
        if (manifest is null) return Failed("LegacyUnverified");
        if (manifest.TaskId != (job.TaskId ?? job.JobId)) return Failed("ArtifactOwnershipMismatch");
        var inspector = new GitArtifactInspector();
        if (supplemental && (remediationJobs is null ||
            await remediationJobs.ResolveForJobAsync(job, ArtifactDependencyRemediationJobs.RepairType, ct) is not { } repair ||
            repair.Manifest.UserId != userId || !await ValidateSupplementalManifestAsync(manifest, repair, inspector, ct)))
            return Failed("ArtifactRepairAuthorizationChanged");
        var receipt = new ForgeArtifactVerificationReceipt { Manifest = manifest, ManifestHash = GitArtifactInspector.ManifestHash(manifest) };
        var planError = await ValidatePlanAsync(manifest, userId, jobs, ct, supplemental);
        if (planError is not null) return Failed(planError, receipt);
        var planJobs = LatestPlanJobs(jobs, manifest, supplemental ? job.JobId : null);
        var completedForgeJobs = planJobs.Where(x => x.JobId != job.JobId && x.Status == BackgroundJobStatus.Completed &&
            CodexFlow.Core.Workers.WorkerJobTypes.TryResolveWorkerType(x.JobType, out var workerType) &&
            workerType == CodexFlow.Core.Protocols.WorkerType.Forge).ToArray();
        if (completedForgeJobs.Any(x => ForgeArtifactManifestFactory.ParseManifest(x.ResultPayloadJson) is null))
            return Failed("LegacyUnverifiedParent", receipt);
        var parents = completedForgeJobs
            .Select(x => ForgeArtifactManifestFactory.ParseManifest(x.ResultPayloadJson)).OfType<ForgeArtifactManifest>().ToArray();
        // A newer successful attempt must never be replaced with stale evidence.
        if (!planJobs.Any(x => x.JobId == job.JobId))
            return Failed("ArtifactSuperseded", receipt);
        var selectedProjectUrl = session.ProjectUrl;
        if (runtimeSessions is not null)
        {
            var runtimeSession = await runtimeSessions.GetSessionAsync(request.SessionId, ct);
            if (runtimeSession is not null)
            {
                if (runtimeSession.Id != request.SessionId || runtimeSession.UserId != userId)
                    return Failed("ArtifactOwnershipMismatch", receipt);
                selectedProjectUrl = runtimeSession.ProjectUrl?.AbsoluteUri ?? selectedProjectUrl;
            }
        }
        var root = await ResolveAuthorizedRepositoryAsync(session.WorkspacePath, selectedProjectUrl, job.PayloadJson, inspector, ct);
        if (string.IsNullOrWhiteSpace(root)) return Failed("ArtifactRepositoryUnavailable", receipt);
        var repositoryAuthorization = LocalRepositoryAuthorization.Evaluate(root, session.WorkspacePath, configuration);
        if (!repositoryAuthorization.Allowed)
            return Failed(repositoryAuthorization.Reason == LocalRepositoryDenial.InvalidConfiguration
                ? "ArtifactRepositoryAuthorizationMisconfigured" : "ArtifactRepositoryNotAuthorized", receipt);
        var error = await inspector.ValidateAsync(manifest, root, userId, request.SessionId, job.JobId, job.Attempt, parents, ct);
        if (error is not null) return Failed(error, receipt);
        receipt = receipt with { IdentityVerified = true };

        var localPolicy = LocalModeVerificationPolicy.Evaluate(configuration, executionOptions);
        if (localPolicy.IsLocalBackend)
        {
            return await HandleLocalBackendAsync(job, manifest, receipt, localPolicy.Policy, ct);
        }

        var context = new TrustedExecutionContext
        {
            UserId = userId, SessionId = request.SessionId, JobId = job.JobId, TaskId = manifest.TaskId,
            AttemptId = $"{job.JobId}:{job.Attempt}", WorkspaceRoot = manifest.WorktreePath,
            BaseCommit = manifest.HeadCommit, ScopeHash = manifest.ScopeHash, Scope = ExportScope.Empty,
            Deadline = DateTimeOffset.UtcNow.AddMinutes(20)
        };
        var image = configuration["ArtifactVerification:Image"];
        if (string.IsNullOrWhiteSpace(image)) return Failed("VerificationImageNotConfigured", receipt);
        receipt = receipt with { VerificationImage = image };
        var opened = await execution.OpenSessionAsync(context, new(image, PinToBaseCommit: true), ct);
        if (!opened.Decision.IsAllowed || opened.Session is null) return Failed(opened.Decision.ReasonCode, receipt);
        await using var defaultSession = opened.Session;
        if (defaultSession.Layout.Backend == ExecutionBackend.Local)
        {
            return await HandleLocalBackendAsync(job, manifest, receipt, localPolicy.Policy, ct);
        }
        // The language-specific part (find the project, restore, build, test, read the test evidence) lives in an IProjectVerifier.
        var verifier = await ProjectVerifierSelector.SelectAsync(_projectVerifiers, defaultSession, ct);
        if (verifier is null) return Failed("ArtifactProjectCoverageUnavailable", receipt);
        IIsolatedExecutionSession isolated = defaultSession;
        // A language with its own image verifies in a fresh snapshot of that image (the snapshot used for detection only read files).
        var languageImage = verifier.ImageConfigurationKey is { } imageKey ? configuration[imageKey] : null;
        IsolatedSessionOpenResult? languageOpened = null;
        if (!string.IsNullOrWhiteSpace(languageImage) && !string.Equals(languageImage, image, StringComparison.Ordinal))
        {
            languageOpened = await execution.OpenSessionAsync(context, new(languageImage, PinToBaseCommit: true), ct);
            if (!languageOpened.Decision.IsAllowed || languageOpened.Session is null) return Failed(languageOpened.Decision.ReasonCode, receipt);
            isolated = languageOpened.Session;
            receipt = receipt with { VerificationImage = languageImage };
        }

        await using var languageSession = languageOpened?.Session;
        if (isolated.Layout.Backend == ExecutionBackend.Local)
        {
            return await HandleLocalBackendAsync(job, manifest, receipt, localPolicy.Policy, ct);
        }
        var runner = new VerificationStageRunner(isolated, receipt, manifest.JobId, logger);
        var verificationFailure = await verifier.VerifyAsync(runner, ct);
        receipt = runner.Receipt;
        if (verificationFailure is not null) return await FinalizeAsync(Failed(verificationFailure, receipt));
        // Audit a fresh immutable snapshot, not the filesystem modified by the project's build/test code.
        var auditOpen = await execution.OpenSessionAsync(context, new(image, PinToBaseCommit: true), ct);
        if (!auditOpen.Decision.IsAllowed || auditOpen.Session is null)
            return await FinalizeAsync(Failed(auditOpen.Decision.ReasonCode, receipt));
        await using var auditSession = auditOpen.Session;
        if (auditSession.Layout.Backend == ExecutionBackend.Local)
        {
            return await HandleLocalBackendAsync(job, manifest, receipt, localPolicy.Policy, ct);
        }
        ArtifactAuditResult audit;
        // The final task may touch only tests; include every verified ancestor task's changes.
        var reviewPaths = parents.Append(manifest).SelectMany(artifact => artifact.ChangedPaths)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        // A deleted or renamed-away path has no content in the fixed snapshot. Read what was removed from Git objects on the host
        // (no repository code runs); anything unreadable simply stays without evidence and keeps the model layer at NeedsReview.
        var deletedEvidence = new Dictionary<string, DeletedPathEvidence>(StringComparer.Ordinal);
        foreach (var reviewPath in reviewPaths)
        {
            var preState = await inspector.TryReadDeletedFilePreStateAsync(manifest.WorktreePath, manifest.HeadCommit, reviewPath, ct);
            if (preState is not null) deletedEvidence[reviewPath] = new DeletedPathEvidence(preState.Content, preState.DeletedInCommit);
        }
        // Dependency advisories that already existed when the plan started and were accepted with its approval (never anything the change introduces).
        var existingDebt = await ResolveExistingDependencyDebtAsync(userId, manifest, parents, inspector, ct);
        // What this chain touched, from the chain's starting commit to the head: the model audit answers for those lines. Unknown (no single
        // starting commit, or git could not tell) means null, and then nothing is set aside.
        var changedLines = await ResolveChangedLinesAsync(manifest, parents, reviewPaths, inspector, ct);
        try { audit = await auditService.AuditAsync(manifest, receipt.ManifestHash, auditSession, ct, reviewPaths, deletedEvidence, existingDebt, changedLines); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException or
            UnauthorizedAccessException or ArgumentException or HttpRequestException)
        {
            // Preserve completed technical evidence when the independent security stage fails.
            return await FinalizeAsync(Failed("ArtifactAuditError", receipt with { Audit = new() { State = ArtifactAuditState.Error } }));
        }
        receipt = receipt with { Audit = audit };
        if (audit.State == ArtifactAuditState.Pass &&
            (audit.ReviewedPaths is null || !audit.ReviewedPaths.Order(StringComparer.Ordinal).SequenceEqual(reviewPaths, StringComparer.Ordinal)))
            return await FinalizeAsync(Failed("ArtifactAuditCoverageIncomplete", receipt));
        receipt = receipt with { CompletedAtUtc = DateTimeOffset.UtcNow };
        return await FinalizeAsync(ArtifactQualityGate.Passes(receipt, request.SessionId, request.JobId)
            ? receipt
            : Failed("SecurityGateNotPassed", receipt));

        async Task<ForgeArtifactVerificationReceipt> FinalizeAsync(ForgeArtifactVerificationReceipt result)
        {
            var validationError = await inspector.ValidateAsync(manifest, root, userId, request.SessionId, job.JobId, job.Attempt, parents, ct);
            if (validationError is not null) return Failed(validationError, result with { IdentityVerified = false });
            var currentJobs = await storage.ReadSessionJobsAsync(request.SessionId, ct);
            var current = currentJobs.SingleOrDefault(x => x.JobId == job.JobId);
            if (current is null || current.Attempt != job.Attempt || current.Status != BackgroundJobStatus.Completed ||
                !ArtifactVerificationRecord.HasSameWorkerResult(current.ResultPayloadJson, job.ResultPayloadJson))
                return Failed("ArtifactAttemptChanged", result with { IdentityVerified = false });
            if (supplemental && (remediationJobs is null ||
                await remediationJobs.ResolveForJobAsync(current, ArtifactDependencyRemediationJobs.RepairType, ct) is null))
                return Failed("ArtifactRepairAuthorizationChanged", result with { IdentityVerified = false });
            var currentPlanError = await ValidatePlanAsync(manifest, userId, currentJobs, ct, supplemental);
            if (currentPlanError is not null) return Failed(currentPlanError, result with { IdentityVerified = false });
            var currentParents = LatestPlanJobs(currentJobs, manifest, supplemental ? job.JobId : null).Where(x => x.JobId != job.JobId && x.Status == BackgroundJobStatus.Completed &&
                CodexFlow.Core.Workers.WorkerJobTypes.TryResolveWorkerType(x.JobType, out var workerType) &&
                workerType == CodexFlow.Core.Protocols.WorkerType.Forge).ToArray();
            if (currentParents.Length != completedForgeJobs.Length || currentParents.Any(parent => !completedForgeJobs.Any(original =>
                original.JobId == parent.JobId && original.Attempt == parent.Attempt &&
                ArtifactVerificationRecord.HasSameWorkerResult(original.ResultPayloadJson, parent.ResultPayloadJson))))
                return Failed("ArtifactParentSetChanged", result with { IdentityVerified = false });

            var record = ArtifactVerificationRecord.Create(result);
            if (supplemental && result.FailureCode is not null)
                record = record with { Summary = record.Summary + " 自动补修到此结束，后续变更需要在主会话确认。" };
            var previous = ArtifactVerificationRecord.Read(current.ResultPayloadJson);
            if (previous?.Fingerprint == record.Fingerprint)
                return previous.Receipt;
            if (current.ResultPayloadJson != job.ResultPayloadJson)
                return Failed("ArtifactVerificationSuperseded", result with { IdentityVerified = false });
            return await RecordVerificationAsync(current, userId, record, ct);
        }
    }

    private static async Task<bool> ValidateSupplementalManifestAsync(
        ForgeArtifactManifest manifest, ArtifactDependencyRemediationJobs.AuthorizedRepair repair,
        GitArtifactInspector inspector, CancellationToken ct)
    {
        var source = repair.Manifest;
        if (manifest.BaseCommit != source.HeadCommit || manifest.ChangedPaths is not [NpmArtifactRepair.LockfilePath] ||
            manifest.RepositoryIdentity != source.RepositoryIdentity ||
            !manifest.ParentArtifactIds.Contains(source.ArtifactId, StringComparer.Ordinal) ||
            !await inspector.HasDirectParentAsync(repair.Repository, manifest.HeadCommit, source.HeadCommit, ct))
            return false;
        var updated = await inspector.TryReadRegularFileAtCommitAsync(
            repair.Repository, manifest.HeadCommit, NpmArtifactRepair.LockfilePath, ct);
        return updated is not null && repair.Target.AcceptsOutput(repair.OriginalLock, updated);
    }

    private async Task<ForgeArtifactVerificationReceipt> RecordVerificationAsync(
        BackgroundJob job, string userId, ArtifactVerificationRecord record, CancellationToken ct)
    {
        var manifest = record.Receipt.Manifest!;
        var recordJson = record.Serialize();
        var payload = ArtifactVerificationRecord.Attach(job.ResultPayloadJson!, recordJson);
        var entry = new OutboxEvent
        {
            EventType = ArtifactVerificationRecord.EventType,
            JobId = job.JobId,
            SessionId = manifest.SessionId,
            TaskId = job.TaskId,
            Payload = recordJson,
            OccurredAtUtc = record.Receipt.CompletedAtUtc.UtcDateTime
        };
        var conversationId = jobOutcomes is null ? null
            : await jobOutcomes.FindAnnouncementConversationAsync(manifest.SessionId, userId, null, ct);
        var taskLabel = job.TaskId is { Length: > 0 and <= 40 } taskId &&
            taskId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? $"任务 {taskId}" : $"作业 {job.JobId}";
        var notification = string.IsNullOrEmpty(conversationId) ? null : new IvilsonChatMessage
        {
            ConversationId = conversationId,
            AiContent = $"{taskLabel} · {record.Summary}",
            UserContent = string.Empty,
            MessageType = "notification",
            NotificationMeta = new JObject
            {
                ["event_type"] = ArtifactVerificationRecord.NoticeType,
                ["job_id"] = job.JobId,
                ["commit"] = manifest.HeadCommit,
                ["failure_code"] = record.Receipt.FailureCode
            }.ToString(Formatting.None),
            Created = entry.OccurredAtUtc
        };
        var written = await storage.TryRecordArtifactVerificationAsync(
            job, payload, entry, notification, userId, ct);
        if (!written.Saved)
        {
            var latest = (await storage.FindContinuationAsync(job.JobId, ct))?.Job;
            if (latest?.Status == BackgroundJobStatus.Completed && latest.Attempt == job.Attempt &&
                latest.SessionId == job.SessionId &&
                ArtifactVerificationRecord.HasSameWorkerResult(latest.ResultPayloadJson, job.ResultPayloadJson) &&
                ArtifactVerificationRecord.Read(latest.ResultPayloadJson) is { } saved &&
                saved.Fingerprint == record.Fingerprint)
                return saved.Receipt;
            return Failed("ArtifactVerificationSuperseded", record.Receipt with { IdentityVerified = false });
        }
        outboxSignal?.Pulse();

        if (gateway is not null)
        {
            try
            {
                await gateway.PublishEventAsync(manifest.SessionId, new GatewaySseEvent
                {
                    Type = GatewaySseEventType.SystemMessage,
                    Payload = new Dictionary<string, object?>
                    {
                        ["noticeType"] = ArtifactVerificationRecord.NoticeType,
                        ["jobId"] = job.JobId,
                        ["content"] = written.NotificationSaved ? notification!.AiContent : string.Empty,
                        ["messageId"] = written.NotificationSaved ? notification!.Id + "_n" : null,
                        ["conversationId"] = written.NotificationSaved ? notification!.ConversationId : null
                    }
                }, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Verification was saved but live delivery failed for job {JobId}", job.JobId);
            }
        }
        return record.Receipt;
    }

    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<CodexFlow.Core.Services.ChangedLineRange>>?> ResolveChangedLinesAsync(
        ForgeArtifactManifest manifest, IReadOnlyList<ForgeArtifactManifest> parents, IReadOnlyList<string> reviewPaths, GitArtifactInspector inspector, CancellationToken ct)
    {
        var chainBase = await inspector.FindChainBaseAsync(manifest.WorktreePath, parents.Append(manifest).ToArray(), ct);
        return chainBase is null ? null : await inspector.GetChangedLineRangesAsync(manifest.WorktreePath, chainBase, manifest.HeadCommit, reviewPaths, ct);
    }

    /// <summary>
    /// When the approved plan accepts existing dependency debt, scans the commit the chain started from and returns the advisories found
    /// there. Null (= nothing is accepted, every advisory blocks) when the plan did not accept it, the chain has no single starting
    /// commit, or the base scan could not produce evidence. A missing base scan never loosens the gate.
    /// </summary>
    private async Task<ExistingDependencyDebt?> ResolveExistingDependencyDebtAsync(string userId, ForgeArtifactManifest manifest,
        IReadOnlyList<ForgeArtifactManifest> parents, GitArtifactInspector inspector, CancellationToken ct)
    {
        if (dependencyScan is null) return null;
        // The approval is for exactly this plan hash and version: ValidatePlanAsync has already proven it matches the manifest.
        var plan = await planStore.GetCurrentAsync(manifest.SessionId, ct);
        if (plan?.Approval is not { AcceptsExistingDependencyDebt: true } approval ||
            approval.ApprovedMarkdownHash != manifest.PlanHash || approval.ApprovedPlanVersion != manifest.PlanVersion) return null;

        var chainBase = await inspector.FindChainBaseAsync(manifest.WorktreePath, parents.Append(manifest).ToArray(), ct);
        if (chainBase is null) return null;

        var report = await dependencyScan.ScanCommitAsync(manifest.WorktreePath, chainBase, userId, manifest.SessionId, "chain-base", ct);
        if (!report.Available)
        {
            logger?.LogWarning("Base scan of {Commit} produced no evidence ({Message}); existing dependency debt is not accepted", chainBase, report.Message);
            return null;
        }

        return ExistingDependencyDebt.FromReport(report, approval.ApprovedByUserId, approval.ApprovedAtUtc);
    }

    private static bool Succeeded(IsolatedCommandResult result) =>
        result.Decision.IsAllowed && result.Status == IsolatedCommandStatus.Completed && result.ExitCode == 0 && !result.Truncated;

    private async Task<string?> ValidatePlanAsync(ForgeArtifactManifest manifest, string userId,
        IReadOnlyList<BackgroundJob> jobs, CancellationToken ct, bool supplemental = false)
    {
        if (string.IsNullOrWhiteSpace(manifest.PlanArtifactId) || string.IsNullOrWhiteSpace(manifest.PlanVersion) ||
            string.IsNullOrWhiteSpace(manifest.PlanHash) || manifest.RequiredTaskIds is not { Count: > 0 })
            return "ArtifactPlanUnverified";
        var plan = await planStore.GetCurrentAsync(manifest.SessionId, ct);
        if (plan is null || plan.Id != manifest.PlanArtifactId || plan.Version != manifest.PlanVersion ||
            PlanArtifactSupport.ComputeMarkdownHash(plan.Markdown) != manifest.PlanHash || plan.SessionId != manifest.SessionId)
            return "ArtifactPlanChanged";
        if (plan.Approval?.ApprovedByUserId != userId || plan.Approval.ApprovedMarkdownHash != manifest.PlanHash ||
            plan.Approval.ApprovedPlanVersion != manifest.PlanVersion ||
            !PlanTaskWriteScope.MatchesApproval(plan) ||
            plan.Status is PlanArtifactStatus.Rejected or PlanArtifactStatus.Superseded or PlanArtifactStatus.Failed or
                PlanArtifactStatus.Draft or PlanArtifactStatus.NeedsClarification or PlanArtifactStatus.ReadyForApproval)
            return "ArtifactPlanNotApproved";
        var required = (supplemental ? plan.Tasks.Select(x => x.Id).Append(manifest.TaskId) : plan.Tasks.Select(x => x.Id))
            .Order(StringComparer.Ordinal).ToArray();
        if (required.Length == 0 || required.Any(string.IsNullOrWhiteSpace) || required.Distinct(StringComparer.Ordinal).Count() != required.Length ||
            !required.SequenceEqual(manifest.RequiredTaskIds.Order(StringComparer.Ordinal), StringComparer.Ordinal) ||
            !required.Contains(manifest.TaskId, StringComparer.Ordinal)) return "ArtifactPlanTaskMismatch";
        var latest = LatestPlanJobs(jobs, manifest, supplemental ? manifest.JobId : null);
        if (plan.Approval.ApprovedWriteScopeHash is { } scopeHash)
        {
            foreach (var task in plan.Tasks)
            {
                var completed = latest.FirstOrDefault(item => item.TaskId == task.Id && item.Status == BackgroundJobStatus.Completed);
                if (completed is null ||
                    !JObject.Parse(completed.PayloadJson).TryGetValue("writeScopeHash", out var jobScopeHash) ||
                    jobScopeHash.Value<string>() != scopeHash)
                {
                    return "ArtifactPlanTaskMismatch";
                }

                if (task.WriteScope is null)
                {
                    continue;
                }

                var taskManifest = ForgeArtifactManifestFactory.ParseManifest(completed.ResultPayloadJson);
                if (taskManifest is null || !PlanTaskWriteScope.TryResolve(task, out var scope) ||
                    taskManifest.ScopeHash != TrustedExecutionContextFactory.ComputeScopeHash(scope) ||
                    taskManifest.ChangedPaths.Any(path => !scope.Allows(path)))
                {
                    return "ArtifactTaskScopeMismatch";
                }
            }
        }
        if (supplemental && !latest.Any(job => job.JobId == manifest.JobId && job.Status == BackgroundJobStatus.Completed &&
            job.JobType == ArtifactDependencyRemediationJobs.RepairType))
            return "ArtifactPlanIncomplete";
        return plan.Tasks.Any(task => !latest.Any(x => x.TaskId == task.Id && x.Status == BackgroundJobStatus.Completed &&
            CodexFlow.Core.Workers.WorkerJobTypes.TryResolveWorkerType(x.JobType, out var type) &&
            type == (CodexFlow.Core.Models.CodexTaskClassifier.IsAnalysisTask(task)
                ? CodexFlow.Core.Protocols.WorkerType.Explore : CodexFlow.Core.Protocols.WorkerType.Forge)))
            ? "ArtifactPlanIncomplete" : null;
    }

    internal static BackgroundJob[] LatestPlanJobs(
        IReadOnlyList<BackgroundJob> jobs, ForgeArtifactManifest manifest, string? supplementalJobId = null) =>
        jobs.Where(job =>
        {
            if (string.IsNullOrWhiteSpace(job.PayloadJson) ||
                (ArtifactDependencyRemediationJobs.IsRemediationJob(job.JobType) && job.JobId != supplementalJobId)) return false;
            try
            {
                using var payload = JsonDocument.Parse(job.PayloadJson);
                var root = payload.RootElement;
                return root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("planArtifactId", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == manifest.PlanArtifactId &&
                    root.TryGetProperty("planVersion", out var version) && version.ValueKind == JsonValueKind.String && version.GetString() == manifest.PlanVersion &&
                    root.TryGetProperty("planHash", out var hash) && hash.ValueKind == JsonValueKind.String && hash.GetString() == manifest.PlanHash;
            }
            catch (JsonException) { return false; }
        }).GroupBy(x => x.TaskId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.JobId, StringComparer.Ordinal).First()).ToArray();

    private async Task<ForgeArtifactVerificationReceipt> HandleLocalBackendAsync(
        BackgroundJob expectedJob,
        ForgeArtifactManifest manifest,
        ForgeArtifactVerificationReceipt receipt,
        LocalVerificationModePolicy policy,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var persisted = await PersistLocalVerificationOutcomeAsync(expectedJob, policy, now, ct);
        if (!persisted)
        {
            return Failed("ArtifactAttemptChanged", receipt with { IdentityVerified = false });
        }

        if (policy == LocalVerificationModePolicy.Block)
        {
            return Failed(
                LocalModeVerificationPolicy.BlockedReasonCode,
                receipt with
                {
                    VerificationStatus = LocalModeVerificationPolicy.BlockedStatus,
                    VerificationNotice = "本地执行模式下已配置阻止未隔离验证；请切换 Execution:Backend=Docker 后重试。"
                });
        }

        return receipt with
        {
            FailureCode = null,
            Message = LocalModeVerificationPolicy.UnverifiedNotice,
            VerificationStatus = LocalModeVerificationPolicy.SkippedReasonCode,
            VerifiedWithoutIsolation = true,
            VerificationNotice = LocalModeVerificationPolicy.UnverifiedNotice,
            CompletedAtUtc = now,
            Audit = new ArtifactAuditResult
            {
                State = ArtifactAuditState.NotRun,
                ArtifactId = manifest.ArtifactId,
                Commit = manifest.HeadCommit,
                ManifestHash = receipt.ManifestHash,
                ReasonCode = LocalModeVerificationPolicy.SkippedReasonCode,
                CompletedAtUtc = now,
                Layers =
                [
                    new ArtifactAuditLayerResult
                    {
                        Name = "verification",
                        State = ArtifactAuditState.NotRun,
                        ReasonCode = LocalModeVerificationPolicy.SkippedReasonCode,
                        Message = LocalModeVerificationPolicy.UnverifiedNotice,
                        CompletedAtUtc = now
                    }
                ]
            }
        };
    }

    private async Task<bool> PersistLocalVerificationOutcomeAsync(
        BackgroundJob expectedJob,
        LocalVerificationModePolicy policy,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var payload = string.IsNullOrWhiteSpace(expectedJob.ResultPayloadJson)
            ? new Newtonsoft.Json.Linq.JObject()
            : Newtonsoft.Json.Linq.JObject.Parse(expectedJob.ResultPayloadJson);

        string? errorMessage = expectedJob.ErrorMessage;
        if (policy == LocalVerificationModePolicy.Block)
        {
            // Keep Status=Completed so switching Execution:Backend back to Docker allows direct re-verification.
            errorMessage = "本地执行模式下已配置阻止未隔离验证；请切换 Execution:Backend=Docker 后重试。";
            payload["verification"] = LocalModeVerificationPolicy.BlockedStatus;
            payload["verificationNotice"] = errorMessage;
        }
        else
        {
            payload["verification"] = LocalModeVerificationPolicy.SkippedReasonCode;
            payload["verifiedWithoutIsolation"] = true;
            payload["verificationNotice"] = LocalModeVerificationPolicy.UnverifiedNotice;
        }

        return await storage.TryUpdateVerificationPayloadAsync(
            expectedJob, payload.ToString(Newtonsoft.Json.Formatting.None), errorMessage, now.UtcDateTime, ct);
    }

    private static ForgeArtifactVerificationReceipt Failed(string code, ForgeArtifactVerificationReceipt? receipt = null) =>
        (receipt ?? new()) with { FailureCode = code, Message = code, CompletedAtUtc = DateTimeOffset.UtcNow };

    // The job payload is host-owned. It identifies the exact repository selected at dispatch; do not guess
    // by directory name or last-modified time when a session contains multiple clones.
    internal static async Task<string?> ResolveAuthorizedRepositoryAsync(string sessionRoot, string? projectUrl, string? payload,
        GitArtifactInspector inspector, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionRoot) || !Directory.Exists(sessionRoot)) return null;
        var root = sessionRoot;
        if (!string.IsNullOrWhiteSpace(payload))
        {
            using var json = JsonDocument.Parse(payload);
            if (json.RootElement.TryGetProperty("mainWorkspacePath", out var main) && main.ValueKind == JsonValueKind.String)
                root = main.GetString() ?? sessionRoot;
            else if (json.RootElement.TryGetProperty("workspacePath", out var workspace) && workspace.ValueKind == JsonValueKind.String)
                root = workspace.GetString() ?? sessionRoot;
        }
        if (!Path.IsPathRooted(root) || !Directory.Exists(root)) return null;
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullSession = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionRoot));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // Reject reparse points in the repository's ancestry, including a substituted session directory.
        for (var directory = new DirectoryInfo(fullRoot); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        if (string.Equals(fullRoot, fullSession, comparison) || fullRoot.StartsWith(fullSession + Path.DirectorySeparatorChar, comparison))
            return fullRoot;
        // Gateway can attach an explicitly selected local repository outside its session storage directory.
        // Authorize only the exact persisted project URL, never a path asserted solely by a worker payload.
        if (Uri.TryCreate(projectUrl, UriKind.Absolute, out var selectedProject) && selectedProject.IsFile &&
            string.Equals(fullRoot, Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedProject.LocalPath)), comparison))
            return fullRoot;
        // A retained shadow worktree can be the session root, but both paths must resolve to the same Git store.
        if (!Directory.Exists(Path.Combine(fullSession, ".git")) && !File.Exists(Path.Combine(fullSession, ".git"))) return null;
        return await inspector.GetRepositoryIdentityAsync(fullRoot, ct) == await inspector.GetRepositoryIdentityAsync(fullSession, ct)
            ? fullRoot : null;
    }

}
