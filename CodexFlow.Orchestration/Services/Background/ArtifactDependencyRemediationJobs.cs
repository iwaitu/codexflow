// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using CodexFlow.Application.Jobs;
using CodexFlow.Contracts;
using CodexFlow.Core.Abstractions;
using CodexFlow.Core.Agents;
using CodexFlow.Core.Constants;
using CodexFlow.Core.Execution;
using CodexFlow.Core.Gateway;
using CodexFlow.Core.Models;
using CodexFlow.Core.Planning.Artifacts;
using CodexFlow.Core.Protocols;
using CodexFlow.Core.Services;
using CodexFlow.Core.Workers;
using CodexFlow.Domain.Chat;
using CodexFlow.Domain.Jobs;
using CodexFlow.Orchestration.Hosting;
using CodexFlow.Services.ArtifactAudit;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CodexFlow.Services.Background;

public sealed class ArtifactDependencyRemediationJobs(
    IJobStore jobs, IWorkerJobStore workerJobs, IPlanArtifactStore plans, IGatewayChatStore chat,
    ISessionStore sessions, IIsolatedExecutionService execution, IConfiguration configuration,
    IBackgroundJobSignal jobSignal, IOutboxSignal outboxSignal,
    IJobOutcomeStore? outcomes = null, ICodexGateway? gateway = null, ILogger<ArtifactDependencyRemediationJobs>? logger = null)
{
    internal const string RepairType = "ArtifactDependencyRepair";
    internal const string ReverifyType = "ArtifactDependencyReverification";

    internal async Task<bool> OnVerificationRecordedAsync(OutboxEvent entry, CancellationToken ct)
    {
        if (entry.JobId is null || WorkerProjectionHelpers.ParseJson(entry.Payload)?["fingerprint"]?.Value<string>() is not { } fingerprint)
            return false;
        var (repair, deferred) = await ResolveAsync(entry.JobId, entry.SessionId, fingerprint, ct).ConfigureAwait(false);
        if (repair is not null)
            return await EnqueueAsync(repair, RepairType, repair.Source.JobId, ct).ConfigureAwait(false);
        if (deferred is not null)
            await RecordDeferralAsync(deferred, ct).ConfigureAwait(false);
        return false;
    }

    internal async Task<bool> OnRepairCompletedAsync(string repairJobId, CancellationToken ct)
    {
        var job = await jobs.FindAsync(repairJobId, ct).ConfigureAwait(false);
        if (job is not { JobType: RepairType, Status: BackgroundJobStatus.Completed } ||
            ForgeArtifactManifestFactory.ParseManifest(job.ResultPayloadJson) is not { } manifest)
            return false;
        var repair = await ResolveForJobAsync(job, RepairType, ct).ConfigureAwait(false);
        if (repair is null || manifest.JobId != job.JobId || manifest.Attempt != job.Attempt ||
            manifest.BaseCommit != repair.Manifest.HeadCommit || manifest.HeadCommit == manifest.BaseCommit)
            return false;
        return await EnqueueAsync(repair, ReverifyType, repairJobId, ct).ConfigureAwait(false);
    }

    internal async Task<AuthorizedRepair?> ResolveForJobAsync(BackgroundJob job, string kind, CancellationToken ct)
    {
        var payload = WorkerProjectionHelpers.ParseJson(job.PayloadJson);
        if (job.JobType != kind || payload?["repairSourceJobId"]?.Value<string>() is not { } sourceId ||
            payload["repairFingerprint"]?.Value<string>() is not { } fingerprint ||
            job.JobId != JobId(kind, sourceId, fingerprint))
            return null;

        var (repair, _) = await ResolveAsync(sourceId, job.SessionId, fingerprint, ct).ConfigureAwait(false);
        var expectedTarget = kind == RepairType ? sourceId : JobId(RepairType, sourceId, fingerprint);
        var expectedTaskId = (kind == RepairType ? "repair-" : "reverify-") + job.JobId[..12];
        return repair is not null && job.SessionId == repair.Manifest.SessionId &&
            job.TaskId == expectedTaskId &&
            payload["targetJobId"]?.Value<string>() == expectedTarget &&
            payload["userId"]?.Value<string>() == repair.Manifest.UserId &&
            payload["planArtifactId"]?.Value<string>() == repair.Manifest.PlanArtifactId &&
            payload["planVersion"]?.Value<string>() == repair.Manifest.PlanVersion &&
            payload["planHash"]?.Value<string>() == repair.Manifest.PlanHash &&
            payload["baseRef"]?.Value<string>() == repair.Manifest.HeadCommit &&
            payload["package"]?.Value<string>() == repair.Target.Package &&
            payload["targetVersion"]?.Value<string>() == repair.Target.TargetVersion &&
            payload["requiredTaskIds"] is JArray tasks &&
            tasks.Values<string>().SequenceEqual(repair.Manifest.RequiredTaskIds.Append(expectedTaskId), StringComparer.Ordinal)
            ? repair : null;
    }

    private async Task<(AuthorizedRepair? Repair, RemediationDeferral? Deferred)> ResolveAsync(
        string sourceJobId, string? expectedSessionId, string fingerprint, CancellationToken ct)
    {
        var source = await jobs.FindAsync(sourceJobId, ct).ConfigureAwait(false);
        // A supplemental verification outcome never becomes an input to automatic repair.
        if (source is not { JobType: "ForgeWorker", Status: BackgroundJobStatus.Completed, SessionId: { } sessionId } ||
            sessionId != expectedSessionId ||
            ArtifactVerificationRecord.Read(source.ResultPayloadJson) is not { Receipt.Manifest: { } manifest } record ||
            record.Fingerprint != fingerprint || record.RemediationDeferredReason is not null ||
            manifest.SessionId != sessionId || manifest.JobId != sourceJobId ||
            manifest.TaskId != source.TaskId || manifest.Attempt != source.Attempt ||
            ForgeArtifactManifestFactory.ParseManifest(source.ResultPayloadJson) is not { } workerManifest ||
            ArtifactQualityGate.ComputeManifestHash(workerManifest) != record.Receipt.ManifestHash ||
            record.Receipt is not { FailureCode: "SecurityGateNotPassed", Audit.ReasonCode: ArtifactAuditReasons.VulnerableHigh })
            return default;

        var session = await chat.GetSession(sessionId).ConfigureAwait(false);
        var runtime = await sessions.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
        var plan = await plans.GetCurrentAsync(sessionId, ct).ConfigureAwait(false);
        if (session is null || session.IsArchived || session.UserId != manifest.UserId ||
            (runtime is not null && runtime.UserId != manifest.UserId))
            return default;

        (AuthorizedRepair?, RemediationDeferral?) Defer(DeferredReason reason) => (null, new(source, record, reason));
        if (session.PlanModeActive ||
            (runtime is not null && (runtime.PlanModeActive ||
                HasFlag(runtime.Metadata, PlanGuardMetadataKeys.PlanResetRequired) ||
                HasFlag(runtime.Metadata, PlanGuardMetadataKeys.PlanPatchPending))) ||
            !IsCurrentApprovedPlan(plan, manifest))
            return Defer(DeferredReason.PlanChanged);
        if (plan!.Approval?.AllowsCompatibleDependencyRemediation != true)
            return Defer(DeferredReason.ApprovalMissing);
        if (NpmArtifactRepair.GetCandidate(record.Receipt) is not { } candidate)
            return Defer(DeferredReason.PackageNeedsReview);
        if (execution.ActiveBackend != ExecutionBackend.Docker ||
            LocalModeVerificationPolicy.Evaluate(configuration).IsLocalBackend ||
            !BooleanConfiguration.Read(configuration, "Workspace:EnableShadowWorkspace", true) ||
            !BooleanConfiguration.Read(configuration, "Workspace:EnableTaskFileScopeGuard", true))
            return Defer(DeferredReason.IsolationUnavailable);

        var plannedJobs = await workerJobs.ReadSessionJobsAsync(sessionId, ct).ConfigureAwait(false);
        var taskIds = plan.Tasks.Select(task => task.Id).Order(StringComparer.Ordinal).ToArray();
        var latest = ForgeArtifactVerificationService.LatestPlanJobs(
            plannedJobs.Where(job => !IsRemediationJob(job.JobType)).ToArray(), manifest);
        if (!taskIds.SequenceEqual(manifest.RequiredTaskIds.Order(StringComparer.Ordinal), StringComparer.Ordinal) ||
            !latest.Any(job => job.JobId == sourceJobId) ||
            plan.Tasks.Any(task => !latest.Any(job => job.TaskId == task.Id && job.Status == BackgroundJobStatus.Completed &&
                WorkerJobTypes.TryResolveWorkerType(job.JobType, out var worker) &&
                worker == (CodexTaskClassifier.IsAnalysisTask(task) ? WorkerType.Explore : WorkerType.Forge))) ||
            plannedJobs.Any(job => job.JobType is "ForgeWorker" or RepairType && job.JobId != JobId(RepairType, sourceJobId, fingerprint) &&
                job.Status is BackgroundJobStatus.Queued or BackgroundJobStatus.Running or BackgroundJobStatus.WaitingUser))
            return Defer(DeferredReason.PlanJobsChanged);

        var inspector = new GitArtifactInspector();
        try
        {
            var root = await ForgeArtifactVerificationService.ResolveAuthorizedRepositoryAsync(session.WorkspacePath,
                runtime?.ProjectUrl?.AbsoluteUri ?? session.ProjectUrl, source.PayloadJson, inspector, ct)
                .ConfigureAwait(false);
            if (root is null || !LocalRepositoryAuthorization.Evaluate(root, session.WorkspacePath, configuration).Allowed ||
                await inspector.GetRepositoryIdentityAsync(root, ct).ConfigureAwait(false) != manifest.RepositoryIdentity)
                return Defer(DeferredReason.RepositoryUnavailable);
            if (!CanRepairLockfile(plan, root))
                return Defer(DeferredReason.FileScopeDenied);

            foreach (var config in new[] { ".npmrc", "npm-shrinkwrap.json" })
                if (await inspector.HasPathAtCommitAsync(root, manifest.HeadCommit, config, ct).ConfigureAwait(false))
                    return Defer(DeferredReason.LockfileNeedsReview);
            var originalManifest = await inspector.TryReadRegularFileAtCommitAsync(root, manifest.HeadCommit, NpmArtifactRepair.ManifestPath, ct);
            var originalLock = await inspector.TryReadRegularFileAtCommitAsync(root, manifest.HeadCommit, NpmArtifactRepair.LockfilePath, ct);
            var target = NpmArtifactRepair.Bind(candidate, originalManifest, originalLock);
            return target is null ? Defer(DeferredReason.LockfileNeedsReview) :
                (new(source, manifest, fingerprint, root, originalManifest!, originalLock!, target), null);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or
            ArgumentException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
        {
            return Defer(DeferredReason.RepositoryUnavailable);
        }
    }

    internal static bool IsRemediationJob(string kind) => kind is RepairType or ReverifyType;

    internal static bool MatchesApprovedPlan(PlanArtifact? plan, ForgeArtifactManifest manifest)
        => IsCurrentApprovedPlan(plan, manifest) && plan!.Approval!.AllowsCompatibleDependencyRemediation;

    private static bool IsCurrentApprovedPlan(PlanArtifact? plan, ForgeArtifactManifest manifest)
        => plan is { Status: PlanArtifactStatus.ReadyToExecute or PlanArtifactStatus.Executing or PlanArtifactStatus.Completed,
                Approval: { } approval } &&
           plan.SessionId == manifest.SessionId && plan.Id == manifest.PlanArtifactId && plan.Version == manifest.PlanVersion &&
           PlanArtifactSupport.ComputeMarkdownHash(plan.Markdown) == manifest.PlanHash &&
           PlanTaskWriteScope.MatchesApproval(plan) &&
           approval.ApprovedByUserId == manifest.UserId && approval.ApprovedMarkdownHash == manifest.PlanHash &&
           approval.ApprovedPlanVersion == manifest.PlanVersion;

    private async Task RecordDeferralAsync(RemediationDeferral deferred, CancellationToken ct)
    {
        var (source, record, reason) = deferred;
        if (await jobs.FindAsync(JobId(RepairType, source.JobId, record.Fingerprint), ct).ConfigureAwait(false) is { } existing)
        {
            CheckExisting(existing, RepairType, source, record.Fingerprint, source.JobId);
            return;
        }

        var manifest = record.Receipt.Manifest!;
        var updated = record with { RemediationDeferredReason = reason.ToString() };
        var payload = ArtifactVerificationRecord.Attach(source.ResultPayloadJson!, updated.Serialize());
        var entry = new OutboxEvent
        {
            EventType = ArtifactVerificationRecord.RemediationDeferredEventType, JobId = source.JobId,
            SessionId = manifest.SessionId, TaskId = source.TaskId,
            Payload = new JObject { ["fingerprint"] = record.Fingerprint, ["reason"] = updated.RemediationDeferredReason }
                .ToString(Formatting.None)
        };
        var conversationId = outcomes is null ? null
            : await outcomes.FindAnnouncementConversationAsync(manifest.SessionId, manifest.UserId, null, ct).ConfigureAwait(false);
        var task = source.TaskId;
        var label = task is { Length: > 0 and <= 40 } &&
            task.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? $"任务 {task}" : $"作业 {source.JobId}";
        var notification = string.IsNullOrWhiteSpace(conversationId) ? null : new IvilsonChatMessage
        {
            ConversationId = conversationId,
            AiContent = $"{label} · {ArtifactVerificationRecord.DescribeRemediationDeferral(updated.RemediationDeferredReason!)}",
            MessageType = "notification",
            NotificationMeta = new JObject
            {
                ["event_type"] = ArtifactVerificationRecord.NoticeType, ["job_id"] = source.JobId,
                ["commit"] = manifest.HeadCommit, ["remediation_deferred_reason"] = updated.RemediationDeferredReason
            }.ToString(Formatting.None),
            Created = entry.OccurredAtUtc
        };
        var written = await workerJobs.TryRecordArtifactVerificationAsync(source, payload, entry, notification, manifest.UserId, ct)
            .ConfigureAwait(false);
        if (!written.Saved)
        {
            var latest = await jobs.FindAsync(source.JobId, ct).ConfigureAwait(false);
            if (latest?.Status == BackgroundJobStatus.Completed && latest.Attempt == source.Attempt &&
                latest.SessionId == source.SessionId &&
                ArtifactVerificationRecord.Read(latest.ResultPayloadJson) is { RemediationDeferredReason: null } pending &&
                pending.Fingerprint == record.Fingerprint)
                throw new InvalidOperationException("The current artifact remediation decision must be projected again.");
            return;
        }
        outboxSignal.Pulse();

        if (gateway is not null)
        {
            try
            {
                await gateway.PublishEventAsync(manifest.SessionId, new GatewaySseEvent
                {
                    Type = GatewaySseEventType.SystemMessage,
                    Payload = new Dictionary<string, object?>
                    {
                        ["noticeType"] = ArtifactVerificationRecord.NoticeType, ["jobId"] = source.JobId,
                        ["content"] = written.NotificationSaved ? notification!.AiContent : string.Empty,
                        ["messageId"] = written.NotificationSaved ? notification!.Id + "_n" : null,
                        ["conversationId"] = written.NotificationSaved ? notification!.ConversationId : null
                    }
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning(ex, "Remediation deferral was saved but live delivery failed for job {JobId}", source.JobId);
            }
        }
    }

    private static bool CanRepairLockfile(PlanArtifact plan, string root)
    {
        if (plan.Approval?.ApprovedWriteScopeHash is not null)
        {
            return !plan.Tasks.Any(task => PlanTaskWriteScope.TryNormalize(task.ForbiddenPaths ?? [], out var excluded) &&
                    excluded.Any(path => string.Equals(path.TrimEnd('/'), NpmArtifactRepair.LockfilePath, StringComparison.OrdinalIgnoreCase))) &&
                plan.Tasks.Any(task => PlanTaskWriteScope.TryResolve(task, out var approved) &&
                    approved.Allows(NpmArtifactRepair.LockfilePath));
        }

        var scopes = plan.Tasks.Select(task => TaskFileScopeGuard.BuildTaskFileScope(task, root)).ToArray();
        return !scopes.Any(scope => scope.DisallowedDirectories.Contains(NpmArtifactRepair.LockfilePath)) &&
            scopes.Any(scope => scope.DeclaredOutputFiles.Contains(NpmArtifactRepair.LockfilePath, StringComparer.Ordinal) &&
                TaskFileScopeGuard.IsPathInScope(NpmArtifactRepair.LockfilePath, scope));
    }

    private static bool HasFlag<T>(IDictionary<string, T> metadata, string key) =>
        metadata.TryGetValue(key, out var value) && bool.TryParse(value?.ToString(), out var enabled) && enabled;

    private async Task<bool> EnqueueAsync(AuthorizedRepair repair, string kind, string target, CancellationToken ct)
    {
        var id = JobId(kind, repair.Source.JobId, repair.Fingerprint);
        var manifest = repair.Manifest;
        var taskId = kind == RepairType ? "repair-" + id[..12] : "reverify-" + id[..12];
        if (await jobs.FindAsync(id, ct).ConfigureAwait(false) is { } existing)
        {
            CheckExisting(existing, kind, repair.Source, repair.Fingerprint, target);
            return false;
        }
        var payload = new JObject
        {
            ["sessionId"] = manifest.SessionId, ["userId"] = manifest.UserId,
            ["workspacePath"] = repair.Repository, ["mainWorkspacePath"] = repair.Repository,
            ["planArtifactId"] = manifest.PlanArtifactId, ["planVersion"] = manifest.PlanVersion, ["planHash"] = manifest.PlanHash,
            ["requiredTaskIds"] = new JArray(manifest.RequiredTaskIds.Append(taskId)),
            ["repairSourceJobId"] = repair.Source.JobId, ["repairFingerprint"] = repair.Fingerprint,
            ["targetJobId"] = target, ["baseRef"] = manifest.HeadCommit,
            ["package"] = repair.Target.Package, ["targetVersion"] = repair.Target.TargetVersion,
            ["description"] = kind == RepairType ? $"兼容依赖补修 {repair.Target.Package}" : "对补修后的提交执行隔离验收"
        }.ToString(Formatting.None);
        var job = new BackgroundJob { JobId = id, SessionId = manifest.SessionId, TaskId = taskId, JobType = kind, PayloadJson = payload };
        try
        {
            await jobs.CreateAsync(job,
                new JobCheckpoint { JobId = id, SessionId = manifest.SessionId, TaskId = taskId, CurrentStep = "Queued", CheckpointData = payload },
                new OutboxEvent { JobId = id, SessionId = manifest.SessionId, TaskId = taskId, EventType = "JobCreated", Payload = payload }, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException || ex.GetType().Name == "DbUpdateException")
        {
            var saved = await jobs.FindAsync(id, ct).ConfigureAwait(false);
            if (saved is null) throw;
            CheckExisting(saved, kind, repair.Source, repair.Fingerprint, target);
            return false;
        }
        jobSignal.Pulse();
        outboxSignal.Pulse();
        return true;
    }

    private static void CheckExisting(BackgroundJob existing, string kind, BackgroundJob source, string fingerprint, string target)
    {
        var payload = WorkerProjectionHelpers.ParseJson(existing.PayloadJson);
        if (existing.JobType != kind || existing.SessionId != source.SessionId ||
            payload?["repairSourceJobId"]?.Value<string>() != source.JobId ||
            payload["repairFingerprint"]?.Value<string>() != fingerprint ||
            payload["targetJobId"]?.Value<string>() != target)
            throw new InvalidOperationException("Conflicting artifact remediation job identity.");
    }

    internal static string JobId(string kind, string sourceJobId, string fingerprint) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{kind}\n{sourceJobId}\n{fingerprint}")))[..26];

    internal sealed record AuthorizedRepair(BackgroundJob Source, ForgeArtifactManifest Manifest, string Fingerprint,
        string Repository, string OriginalManifest, string OriginalLock, NpmArtifactRepair Target);

    private sealed record RemediationDeferral(BackgroundJob Source, ArtifactVerificationRecord Record, DeferredReason Reason);

    private enum DeferredReason
    {
        ApprovalMissing, FileScopeDenied, PackageNeedsReview, IsolationUnavailable, PlanChanged, PlanJobsChanged,
        RepositoryUnavailable, LockfileNeedsReview
    }
}
