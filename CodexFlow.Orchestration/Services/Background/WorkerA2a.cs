// Copyright (c) 2026 iwaitu
// SPDX-License-Identifier: MPL-2.0

using CodexFlow.Application.Jobs;
using CodexFlow.Application.Jobs.Dtos;
using CodexFlow.Domain.Jobs;

namespace CodexFlow.Services.Background;

internal static class WorkerA2a
{
    internal const string SendMessage = "SendMessage";
    internal static string TaskId(string jobId, int attempt) => $"{jobId}:attempt:{attempt}";

    internal static WorkerA2aTaskDto? Project(BackgroundJobDto view, JobViewSnapshot row)
    {
        if (row.SessionId is not { Length: > 0 } contextId) return null;
        var id = TaskId(row.JobId, row.Attempt);
        var state = row.StatusCode switch
        {
            BackgroundJobStatus.Queued => "TASK_STATE_SUBMITTED",
            BackgroundJobStatus.Running => "TASK_STATE_WORKING",
            BackgroundJobStatus.WaitingUser => "TASK_STATE_INPUT_REQUIRED",
            BackgroundJobStatus.Completed => "TASK_STATE_COMPLETED",
            BackgroundJobStatus.Failed or BackgroundJobStatus.FailedRecoveryNeeded => "TASK_STATE_FAILED",
            BackgroundJobStatus.Cancelled => "TASK_STATE_CANCELED",
            _ => "TASK_STATE_UNKNOWN"
        };
        var note = row.StatusCode switch
        {
            BackgroundJobStatus.Queued => "已排队",
            BackgroundJobStatus.Running => row.LatestCheckpointStep ?? "执行中",
            BackgroundJobStatus.WaitingUser => row.WaitingReason,
            BackgroundJobStatus.Completed => view.ResultExcerpt ?? row.ShortSummary,
            BackgroundJobStatus.Failed or BackgroundJobStatus.FailedRecoveryNeeded => view.Failure?.Message ?? row.ErrorMessage,
            _ => null
        };
        note = JobViewService.BoundedDisplayText(note, 1500);
        var report = note is null ? null : new WorkerA2aMessageDto(
            $"{id}:{row.LatestSeq}:{state}", "ROLE_AGENT", contextId, id, [new(note)]);
        var artifacts = new List<WorkerA2aArtifactDto>();
        if (row.StatusCode == BackgroundJobStatus.Completed && view.ResultExcerpt is { Length: > 0 } result)
            artifacts.Add(new($"{id}:result", "执行结果", [new(result)]));
        if (view.CandidateCommit is { Length: > 0 } commit)
            artifacts.Add(new($"{id}:candidate", "候选提交", [new(commit)]));
        return new(id, contextId, new(state, report), row.Attempt > 0 ? [TaskId(row.JobId, row.Attempt - 1)] : [], artifacts.ToArray());
    }

    // A local SendMessage addresses one trusted task in its session. The resulting Task is read back from the host.
    internal static async Task<(RetryOutcome Outcome, WorkerA2aTaskDto? Task)> SendMessageAsync(
        WorkerA2aMessageDto message, JobViewSnapshot target, IBackgroundJobService jobs, IJobViewService views)
    {
        if (message.Role != "ROLE_USER" || message.ContextId != target.SessionId ||
            message.TaskId != TaskId(target.JobId, target.Attempt) || message.Parts.Length != 1)
            return (new(BackgroundJobCommandResult.Conflict, "task_binding_changed", "作业尝试已变化。"), null);
        var outcome = await jobs.RetrySingleTaskAsync(target.JobId, message.Parts[0].Text, target.Attempt, message.MessageId)
            .ConfigureAwait(false);
        var view = await views.GetViewAsync(target.JobId).ConfigureAwait(false);
        return (outcome, view?.SessionId == target.SessionId ? view?.A2aTask : null);
    }
}
