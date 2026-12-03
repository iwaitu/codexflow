// Copyright (c) 2026 iwaitu
// SPDX-License-Identifier: MPL-2.0

using CodexFlow.Application.Jobs;
using CodexFlow.Application.Jobs.Dtos;
using CodexFlow.Core.Abstractions;
using CodexFlow.Core.Gateway;
using CodexFlow.Core.Workers;
using CodexFlow.Services.Background;
using Microsoft.Extensions.DependencyInjection;

namespace CodexFlow.Gateway;

public sealed partial class GatewayMessageProcessor
{
    private async Task<string?> HandleSingleTaskRecoveryAsync(GatewayMessage message, bool planning, CancellationToken ct)
    {
        if (!SingleTaskRecovery.TryParse(message.Content, out var command)) return null;
        if (command is null) return "如需执行，请明确指定一项任务，例如“只重试 T4”或“复验 T4”。本次未派发作业。";
        if (planning) return "当前处于规划模式。退出规划模式后可操作原任务。";
        await using var scope = _scopeFactory.CreateAsyncScope();
        var plans = scope.ServiceProvider.GetService<IPlanArtifactStore>();
        var plan = plans is null ? null : await plans.GetCurrentAsync(message.SessionId, ct).ConfigureAwait(false);
        if (plan is null || plan.SessionId != message.SessionId || plan.Approval?.ApprovedByUserId != message.UserId)
            return "当前会话没有你批准的对应计划。";
        var targets = plan.Tasks.Where(t => string.Equals(t.Id, command.TaskId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (targets.Length != 1) return $"当前计划无法唯一定位 {command.TaskId}。";
        var task = targets[0];
        var jobType = WorkerJobTypes.ToJobType(ResolveWorkerTypeForTask(task));
        var row = await PlanTaskRetryBinding.FindLatestAsync(_jobReadStore, message.SessionId, task.Id, jobType, plan, ct)
            .ConfigureAwait(false);
        var payload = WorkerProjectionHelpers.ParseJson(row?.PayloadJson);
        if (row is null || row.SessionId != message.SessionId || payload is null ||
            !PlanTaskRetryBinding.CanRetry(payload, plan, task.Id))
            return $"当前获批计划中没有可关联的 {task.Id} 原作业。";
        var views = scope.ServiceProvider.GetRequiredService<IJobViewService>();
        var view = await views.GetViewAsync(row.JobId).ConfigureAwait(false);
        if (view?.SessionId != message.SessionId || view.TaskId != task.Id || view.A2aTask is not { } a2a)
            return $"{task.Id} 的原作业记录已变化，请刷新后再操作。";

        await TurnBackgroundJobs.RecordReferenceAsync(message.SessionId, row.JobType, row.JobId).ConfigureAwait(false);
        var candidateAction = view.CandidateCommit is null ? "当前尝试没有可复验的候选提交。" :
            $"可以在作业卡点击“复验此提交”检查候选 {view.CandidateCommit[..Math.Min(8, view.CandidateCommit.Length)]}。";
        if (command.Recheck)
        {
            if (view.CandidateCommit is not { } commit) return $"{task.Id} 的原作业已关联。{candidateAction}";
            var checks = scope.ServiceProvider.GetService<CandidateCheckService>();
            if (checks is null) return $"{task.Id} 的原作业已关联。当前宿主未启用候选复验。";
            var requestCheck = new CodexFlow.Contracts.CandidateCheckRequest(message.SessionId, row.JobId, row.Attempt, commit)
            {
                ExpectedOperationId = view.CandidateCheck?.OperationId
            };
            var (_, receipt) = await checks.RequestAsync(message.UserId, requestCheck, ct).ConfigureAwait(false);
            return receipt?.Status switch
            {
                "working" => $"{task.Id} 的候选提交已开始复验。",
                "passed" => $"{task.Id} 的候选提交已有通过的复验回执。",
                "failed" or "interrupted" => $"{task.Id} 的候选复验已有回执，可在作业卡查看。",
                _ => $"{task.Id} 的候选提交未能确认，请刷新作业卡查看当前尝试。"
            };
        }
        if (view.ManualRetryCount >= view.MaxManualRetries)
            return $"{task.Id} 已用完 {view.ManualRetryCount}/{view.MaxManualRetries} 次手动重试。{candidateAction}";
        var request = new WorkerA2aMessageDto(message.MessageId, "ROLE_USER", message.SessionId, a2a.Id, [new(command.Guidance)]);
        var (outcome, updated) = await WorkerA2a.SendMessageAsync(request, row, _jobService, views).ConfigureAwait(false);
        if (outcome.Result == BackgroundJobCommandResult.Success &&
            (updated is null || updated.ContextId != message.SessionId || updated.Id == request.TaskId))
            return $"{task.Id} 已提交重试，正在等待宿主确认新尝试。";
        return outcome.Result switch
        {
            BackgroundJobCommandResult.Success => $"{task.Id} 已提交重试，仅执行这一项。",
            BackgroundJobCommandResult.NoOp => $"{task.Id} 的本次重试已提交。",
            _ => $"{task.Id} 未重试。{outcome.Reason ?? "作业当前状态不支持重试。"}"
        };
    }
}
