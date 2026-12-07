// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using CodexFlow.Application.Jobs;
using CodexFlow.Application.Jobs.Dtos;
using CodexFlow.Core.Gateway;
using CodexFlow.Core.Models.Jobs;
using CodexFlow.Core.Protocols;
using CodexFlow.Core.Workers;
using CodexFlow.Orchestration.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace CodexFlow.Services.Background
{
    /// <summary>
    /// 后台作业只读视图服务。
    /// </summary>
    /// <remarks>
    /// 该服务优先从 Redis 热视图读取当前状态，并在必要时回退到数据库或 Mongo 历史表。
    /// </remarks>
    public class JobViewService : IJobViewService
    {
        private readonly IJobReadStore _jobs;
        private readonly IJobHotView _hotView;
        private readonly IServiceProvider _serviceProvider;

        /// <summary>
        /// 初始化作业视图服务，热视图由 <paramref name="hotView"/> 提供（可以为空缓存）。
        /// </summary>
        public JobViewService(IJobReadStore jobs, IJobHotView hotView, IServiceProvider serviceProvider)
        {
            _jobs = jobs;
            _hotView = hotView;
            _serviceProvider = serviceProvider;
        }

        /// <summary>
        /// 获取单个后台作业的当前视图。
        /// </summary>
        /// <param name="jobId">作业标识。</param>
        /// <returns>返回包含状态、恢复信息和验证摘要的视图；不存在时返回 <see langword="null"/>。</returns>
        public async Task<BackgroundJobDto?> GetViewAsync(string jobId)
        {
            // Try Redis first
            var redisData = await _hotView.GetAsync(jobId);
            var dbSnapshotRaw = await _jobs.FindViewAsync(jobId);
            if (dbSnapshotRaw is not null) dbSnapshotRaw = ForCurrentAttempt(dbSnapshotRaw);

            var dbSnapshot = dbSnapshotRaw == null
                ? null
                : new
                {
                    dbSnapshotRaw.JobId,
                    dbSnapshotRaw.SessionId,
                    dbSnapshotRaw.TaskId,
                    dbSnapshotRaw.JobType,
                    dbSnapshotRaw.RunnerId,
                    dbSnapshotRaw.Status,
                    dbSnapshotRaw.UpdatedAtUtc,
                    dbSnapshotRaw.WaitingUser,
                    dbSnapshotRaw.WaitingReason,
                    dbSnapshotRaw.ResumeToken,
                    dbSnapshotRaw.LatestCheckpointStep,
                    dbSnapshotRaw.LatestSeq,
                    WorkerType = WorkerProjectionHelpers.ResolveWorkerType(dbSnapshotRaw.JobType),
                    StateKind = WorkerProjectionHelpers.ResolveStateKind(
                        dbSnapshotRaw.Status,
                        dbSnapshotRaw.ResultPayloadJson,
                        dbSnapshotRaw.Attempt,
                        dbSnapshotRaw.LatestCheckpointStep),
                    RecoveryNeeded = WorkerProjectionHelpers.ResolveRecoveryNeeded(dbSnapshotRaw.Status, dbSnapshotRaw.ResultPayloadJson),
                    RecoveryReason = WorkerProjectionHelpers.ResolveRecoveryReason(dbSnapshotRaw.ResultPayloadJson),
                    ResumeStrategy = WorkerProjectionHelpers.ResolveResumeStrategy(dbSnapshotRaw.ResultPayloadJson),
                    ResumeGuidance = WorkerProjectionHelpers.ResolveResumeGuidance(dbSnapshotRaw.ResultPayloadJson),
                    Verification = WorkerProjectionHelpers.ResolveVerification(dbSnapshotRaw.ResultPayloadJson),
                    ArtifactVerification = ArtifactVerificationRecord.Read(dbSnapshotRaw.ResultPayloadJson)?.ToDto(),
                    Failure = WorkerProjectionHelpers.ResolveFailure(dbSnapshotRaw.Status, dbSnapshotRaw.ErrorMessage, dbSnapshotRaw.ResultPayloadJson),
                    Summary = WorkerProjectionHelpers.BuildSummary(
                        dbSnapshotRaw.Status,
                        dbSnapshotRaw.PayloadJson,
                        dbSnapshotRaw.ResultPayloadJson,
                        dbSnapshotRaw.ShortSummary,
                        dbSnapshotRaw.WaitingReason,
                        dbSnapshotRaw.ErrorMessage)
                };
            
            if (redisData.Count > 0 && !(dbSnapshotRaw is { Attempt: > 0 } && WorkerJobTypes.IsWorkerJobType(dbSnapshotRaw.JobType)))
            {
                var dict = redisData;
                var redisStatus = dict.GetValueOrDefault("Status", dbSnapshot?.Status ?? "Queued");
                var preferDbTerminalStatus = IsTerminalStatus(dbSnapshot?.Status) && !IsTerminalStatus(redisStatus);
                var effectiveStatus = preferDbTerminalStatus ? dbSnapshot!.Status : redisStatus;
                var effectiveStateKind = IsTerminalStatus(effectiveStatus)
                    ? WorkerProjectionHelpers.ResolveStateKind(effectiveStatus, dbSnapshot?.RecoveryNeeded == true ? dbSnapshotRaw?.ResultPayloadJson : null)
                    : dict.GetValueOrDefault("StateKind") ?? dbSnapshot?.StateKind;
                var effectiveWaitingUser = !IsTerminalStatus(effectiveStatus)
                    && (bool.TryParse(dict.GetValueOrDefault("WaitingUser"), out var waitingUser)
                        ? waitingUser
                        : string.Equals(effectiveStatus, "WaitingUser", StringComparison.Ordinal)
                          || dbSnapshot?.WaitingUser == true);
                var effectiveRecoveryNeeded = string.Equals(effectiveStatus, "FailedRecoveryNeeded", StringComparison.Ordinal)
                    || (!IsTerminalStatus(effectiveStatus)
                        && (bool.TryParse(dict.GetValueOrDefault("RecoveryNeeded"), out var recoveryNeeded)
                            ? recoveryNeeded
                            : dbSnapshot?.RecoveryNeeded == true));
                var redisLatestSeq = long.TryParse(dict.GetValueOrDefault("LatestSeq"), out var seq)
                    ? seq
                    : 0;

                return WithPlanBinding(new BackgroundJobDto
                {
                    JobId = jobId,
                    SessionId = dict.GetValueOrDefault("SessionId") ?? dbSnapshot?.SessionId,
                    TaskId = dict.GetValueOrDefault("TaskId") ?? dbSnapshot?.TaskId,
                    RunnerId = dict.GetValueOrDefault("RunnerId") ?? dbSnapshot?.RunnerId,
                    WorkerType = dict.GetValueOrDefault("WorkerType") ?? dbSnapshot?.WorkerType,
                    StateKind = effectiveStateKind,
                    Summary = dict.GetValueOrDefault("Summary") ?? dbSnapshot?.Summary,
                    WaitingUser = effectiveWaitingUser,
                    WaitingReason = effectiveWaitingUser ? dict.GetValueOrDefault("WaitingReason") ?? dbSnapshot?.WaitingReason : null,
                    RecoveryNeeded = effectiveRecoveryNeeded,
                    RecoveryReason = effectiveRecoveryNeeded ? dict.GetValueOrDefault("RecoveryReason") ?? dbSnapshot?.RecoveryReason : null,
                    ResumeStrategy = effectiveRecoveryNeeded ? dict.GetValueOrDefault("ResumeStrategy") ?? dbSnapshot?.ResumeStrategy : null,
                    ResumeGuidance = effectiveRecoveryNeeded ? dict.GetValueOrDefault("ResumeGuidance") ?? dbSnapshot?.ResumeGuidance : null,
                    Verification = dbSnapshot?.Verification,
                    ArtifactVerification = dbSnapshot?.ArtifactVerification,
                    Failure = IsTerminalStatus(effectiveStatus) ? dbSnapshot?.Failure : null,
                    Status = effectiveStatus,
                    LatestSeq = Math.Max(redisLatestSeq, dbSnapshot?.LatestSeq ?? 0),
                    LatestMessage = dict.GetValueOrDefault("LatestMessage") ?? dict.GetValueOrDefault("Summary") ?? dbSnapshot?.Summary,
                    ResumeToken = effectiveWaitingUser || effectiveRecoveryNeeded
                        ? dict.GetValueOrDefault("ResumeToken") ?? dbSnapshot?.ResumeToken
                        : null,
                    JobType = dict.GetValueOrDefault("JobType") ?? dbSnapshot?.JobType ?? string.Empty,
                    UpdatedAtUtc = DateTime.TryParse(dict.GetValueOrDefault("UpdatedAtUtc"), out var dt)
                        ? dt
                        : dbSnapshot?.UpdatedAtUtc ?? DateTime.UtcNow
                }, dbSnapshotRaw);
            }

            // Fallback to DB
            var job = dbSnapshot == null
                ? null
                : WithPlanBinding(new BackgroundJobDto
                {
                    JobId = dbSnapshot.JobId,
                    SessionId = dbSnapshot.SessionId,
                    TaskId = dbSnapshot.TaskId,
                    RunnerId = dbSnapshot.RunnerId,
                    JobType = dbSnapshot.JobType,
                    WorkerType = dbSnapshot.WorkerType,
                    StateKind = dbSnapshot.StateKind,
                    Summary = dbSnapshot.Summary,
                    Status = dbSnapshot.Status,
                    UpdatedAtUtc = dbSnapshot.UpdatedAtUtc,
                    WaitingUser = dbSnapshot.WaitingUser,
                    WaitingReason = dbSnapshot.WaitingReason,
                    RecoveryNeeded = dbSnapshot.RecoveryNeeded,
                    RecoveryReason = dbSnapshot.RecoveryReason,
                    ResumeStrategy = dbSnapshot.ResumeStrategy,
                    ResumeGuidance = dbSnapshot.ResumeGuidance,
                    Verification = dbSnapshot.Verification,
                    ArtifactVerification = dbSnapshot.ArtifactVerification,
                    Failure = dbSnapshot.Failure,
                    ResumeToken = dbSnapshot.ResumeToken,
                    LatestSeq = dbSnapshot.LatestSeq,
                    LatestMessage = dbSnapshot.Summary
                }, dbSnapshotRaw);

            return job;
        }

        // The runner needs the previous result for recovery. Do not publish it as output of the queued/running retry.
        private static JobViewSnapshot ForCurrentAttempt(JobViewSnapshot job) =>
            job.Attempt > 0 && job.StatusCode is Domain.Jobs.BackgroundJobStatus.Queued or Domain.Jobs.BackgroundJobStatus.Running &&
            WorkerJobTypes.IsWorkerJobType(job.JobType)
                ? job with { ResultPayloadJson = null, ShortSummary = job.StatusCode == Domain.Jobs.BackgroundJobStatus.Queued
                    ? "等待执行本次重试" : job.LatestCheckpointStep ?? "本次重试执行中" }
                : job;

        private static bool IsTerminalStatus(string? status)
            => status is "Completed" or "Failed" or "Cancelled" or "FailedRecoveryNeeded";

        private static BackgroundJobDto WithPlanBinding(BackgroundJobDto view, JobViewSnapshot? job)
        {
            if (job is null || !WorkerJobTypes.TryResolveWorkerType(job.JobType, out var workerType))
            {
                return view;
            }

            var payload = WorkerProjectionHelpers.ParseJson(job.PayloadJson);
            var title = TextValue(payload?["title"]) ?? TextValue(payload?["description"]);
            if (title is not null)
            {
                var firstBreak = title.IndexOfAny(['\r', '\n']);
                view.DisplayTitle = BoundedDisplayText(firstBreak < 0 ? title : title[..firstBreak], 96);
            }
            var result = WorkerProjectionHelpers.ParseJson(job.ResultPayloadJson);
            if (workerType == WorkerType.Forge && IsTerminalStatus(view.Status) && IsTerminalStatus(job.Status))
            {
                view.ForgeRun = ReadForgeRun(result);
            }
            if (view.Status == "Completed" && job.Status == "Completed")
            {
                // Verify's raw result is a structured report with command evidence; the runner projects its conclusion separately.
                var conclusion = workerType == WorkerType.Verify
                    ? TextValue(result?["verificationSummary"]) ?? TextValue(result?["summary"])
                    : TextValue(result?["result"]);
                view.ResultExcerpt = BoundedDisplayText(conclusion, 1500);
            }

            if (workerType is WorkerType.Forge or WorkerType.Explore &&
                payload?["planArtifactId"] is JValue { Value: string planId } &&
                payload["planVersion"] is JValue { Value: string version } &&
                payload["planHash"] is JValue { Value: string hash } &&
                !string.IsNullOrWhiteSpace(planId) &&
                !string.IsNullOrWhiteSpace(version) &&
                !string.IsNullOrWhiteSpace(hash))
            {
                view.PlanArtifactId = planId;
                view.PlanVersion = version;
                view.PlanHash = hash;
            }

            view.Attempt = job.Attempt;
            view.ManualRetryCount = (payload?["failureHistory"] as JArray)?.Count ?? 0;
            view.MaxManualRetries = BackgroundJobService.MaxManualRetries;
            CandidateCheckService.Project(view, job);
            view.A2aTask = WorkerA2a.Project(view, job);
            return view;
        }

        private static string? TextValue(JToken? value) =>
            value is JValue { Value: string text } && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

        internal static JObject? ReadPreviousForgeRun(JObject? result, int attempt) =>
            result?["roundBudget"] is null ? null : OrchestrationPayloadJson.Object(
                ("attempt", attempt), ("roundBudget", result["roundBudget"]),
                ("totalRounds", result["totalRounds"]), ("toolCalls", result["totalToolCalls"]),
                ("durationMs", result["durationMs"]), ("inputTokens", result["inputTokens"]),
                ("cachedInputTokens", result["cachedInputTokens"]), ("outputTokens", result["outputTokens"]),
                ("compactPrompt", result["compactPrompt"]), ("advisoryProgress", result["advisoryProgress"]),
                ("terminationReason", result["terminationReason"]));

        private static ForgeRunDto? ReadForgeRun(JObject? result)
        {
            if (result?["roundBudget"]?.Value<int?>() is not > 0 ||
                TextValue(result["terminationReason"]) is not { } terminationReason)
            {
                return null;
            }

            var verification = result["lastVerification"] as JObject;
            var lastVerification = TextValue(verification?["kind"]) is { } kind &&
                TextValue(verification?["outcome"]) is { } outcome
                ? new ForgeRunVerificationDto(kind, outcome, verification?["exitCode"]?.Value<int?>(),
                    verification?["passed"]?.Value<int?>(), verification?["failed"]?.Value<int?>())
                : null;
            var changedFiles = (result["changedFiles"] as JArray)?.Values<string>()
                .OfType<string>().Select(path => BoundedDisplayText(path, 200)).OfType<string>().Take(20).ToArray() ?? [];
            return new ForgeRunDto(
                result["roundBudget"]!.Value<int>(), result["totalRounds"]?.Value<int?>() ?? 0,
                result["totalToolCalls"]?.Value<int?>() ?? 0, result["durationMs"]?.Value<long?>() ?? 0,
                result["inputTokens"]?.Value<int?>(), result["cachedInputTokens"]?.Value<int?>(), result["outputTokens"]?.Value<int?>(),
                result["compactPrompt"]?.Value<bool?>() ?? false, result["advisoryProgress"]?.Value<bool?>() ?? false,
                terminationReason, changedFiles, result["worktreeRetained"]?.Value<bool?>() ?? false, lastVerification);
        }

        internal static string? BoundedDisplayText(string? text, int limit)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            // A whole JSON report or data block is not a prose excerpt.
            if (text.StartsWith('{') || text.StartsWith("```json", StringComparison.OrdinalIgnoreCase)) return null;
            if (text.StartsWith('[') && text.EndsWith(']'))
            {
                try { JArray.Parse(text); return null; }
                catch (Newtonsoft.Json.JsonReaderException) { /* A Markdown link or plain text can begin with a bracket. */ }
            }
            var (safe, truncated) = ToolEventSanitizer.TruncateText(text, limit);
            if (!truncated) return safe;
            var end = limit - 1;
            if (char.IsHighSurrogate(safe[end - 1])) end--;
            return safe[..end] + "…";
        }

        /// <summary>
        /// 获取指定会话下的全部后台作业视图。
        /// </summary>
        /// <param name="sessionId">会话标识。</param>
        /// <returns>返回按创建时间倒序排列的后台作业列表。</returns>
        public async Task<IEnumerable<BackgroundJobDto>> GetSessionJobsAsync(string sessionId)
        {
            // For listing, we usually hit DB as Redis doesn't maintain a full secondary index for sessions in MVP
            // unless we specifically build one.
            var jobs = await _jobs.ReadSessionViewsAsync(sessionId);

            return jobs.Select(ForCurrentAttempt).Select(job => WithPlanBinding(new BackgroundJobDto
            {
                JobId = job.JobId,
                SessionId = job.SessionId,
                TaskId = job.TaskId,
                RunnerId = job.RunnerId,
                JobType = job.JobType,
                WorkerType = WorkerProjectionHelpers.ResolveWorkerType(job.JobType),
                StateKind = WorkerProjectionHelpers.ResolveStateKind(
                    job.Status,
                    job.ResultPayloadJson,
                    job.Attempt,
                    job.LatestCheckpointStep),
                Summary = WorkerProjectionHelpers.BuildSummary(
                    job.Status,
                    job.PayloadJson,
                    job.ResultPayloadJson,
                    job.ShortSummary,
                    job.WaitingReason,
                    job.ErrorMessage),
                Status = job.Status,
                UpdatedAtUtc = job.UpdatedAtUtc,
                WaitingUser = job.WaitingUser,
                WaitingReason = job.WaitingReason,
                RecoveryNeeded = WorkerProjectionHelpers.ResolveRecoveryNeeded(job.Status, job.ResultPayloadJson),
                RecoveryReason = WorkerProjectionHelpers.ResolveRecoveryReason(job.ResultPayloadJson),
                ResumeStrategy = WorkerProjectionHelpers.ResolveResumeStrategy(job.ResultPayloadJson),
                ResumeGuidance = WorkerProjectionHelpers.ResolveResumeGuidance(job.ResultPayloadJson),
                Verification = WorkerProjectionHelpers.ResolveVerification(job.ResultPayloadJson),
                ArtifactVerification = ArtifactVerificationRecord.Read(job.ResultPayloadJson)?.ToDto(),
                Failure = WorkerProjectionHelpers.ResolveFailure(job.Status, job.ErrorMessage, job.ResultPayloadJson),
                ResumeToken = job.ResumeToken,
                LatestSeq = job.LatestSeq,
                LatestMessage = WorkerProjectionHelpers.BuildSummary(
                    job.Status,
                    job.PayloadJson,
                    job.ResultPayloadJson,
                    job.ShortSummary,
                    job.WaitingReason,
                    job.ErrorMessage)
            }, job));
        }

        /// <summary>
        /// 获取指定后台作业的事件历史。
        /// </summary>
        /// <param name="jobId">作业标识。</param>
        /// <param name="afterSeq">可选的序号下界，仅返回更大的事件。</param>
        /// <returns>返回事件历史流。</returns>
        public async Task<IEnumerable<JobEventLogEntry>> GetHistoryAsync(string jobId, long? afterSeq = null)
        {
            using var scope = _serviceProvider.CreateScope();
            var eventLog = scope.ServiceProvider.GetRequiredService<IJobEventLog>();
            return await eventLog.GetByJobAsync(jobId, afterSeq);
        }
    }
}
