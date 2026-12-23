// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CodexFlow.Application.Jobs;
using CodexFlow.Controllers;
using CodexFlow.Core.Abstractions;
using CodexFlow.Core.Agents.Tools;
using CodexFlow.Core.Execution;
using CodexFlow.Core.Execution.Approval;
using CodexFlow.Core.Gateway;
using CodexFlow.Core.Models;
using CodexFlow.Core.Protocols;
using CodexFlow.Domain.Jobs;
using CodexFlow.Gateway;
using CodexFlow.Local;
using CodexFlow.Orchestration.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace CodexFlow.Core.Tests.Gateway;

public sealed class DailyShellAndWorkModeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "codexflow-daily-wm-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            LocalExecutionService.TryDeleteDirectory(_root);
        }
    }

    [Fact]
    public async Task CreateSession_DailyAssistant_AndWorkModeImmutability_ShouldFollowContract()
    {
        var llm = new FakeStreamingLlmExecutor((_, _) => [new ChatResponseUpdate(ChatRole.Assistant, "ok")]);
        await using var host = await StartHostAsync(llm);
        using var normalClient = host.CreateNormalClient();
        using var controlClient = host.CreateControlClient();

        // 1. Default POST /api/gateway/session creates Development (devsim compat)
        var devResp = await normalClient.PostAsync("/api/gateway/session?name=DevProj", null);
        devResp.EnsureSuccessStatusCode();
        var devJson = await devResp.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        Assert.Equal("Development", devJson!["workMode"]);
        var devSessionId = devJson["sessionId"];

        // 2. ?workMode=daily creates Daily
        var dailyResp = await normalClient.PostAsync("/api/gateway/session?name=DailyNotes&workMode=daily", null);
        dailyResp.EnsureSuccessStatusCode();
        var dailyJson = await dailyResp.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        Assert.Equal("Daily", dailyJson!["workMode"]);
        var dailySessionId = dailyJson["sessionId"];

        // 3. Invalid workMode -> 400
        var invalidResp = await normalClient.PostAsync("/api/gateway/session?name=Bad&workMode=unknown", null);
        Assert.Equal(HttpStatusCode.BadRequest, invalidResp.StatusCode);

        // 4. PATCH mode/workMode rejected with 400 mode_immutable
        var patchModeResp = await normalClient.PatchAsJsonAsync($"/api/gateway/session/{dailySessionId}", new { workMode = "Development" });
        Assert.Equal(HttpStatusCode.BadRequest, patchModeResp.StatusCode);
        var patchBody = await patchModeResp.Content.ReadAsStringAsync();
        Assert.Contains("mode_immutable", patchBody, StringComparison.Ordinal);

        // 5. Daily Assistant shortcut creates & reuses protected "日常助手" in Daily mode
        var assistant1 = await normalClient.PostAsync("/api/gateway/session/daily-assistant", null);
        assistant1.EnsureSuccessStatusCode();
        var a1 = await assistant1.Content.ReadFromJsonAsync<SessionBootstrapResponse>();
        Assert.Equal("日常助手", a1!.WorkspaceName);
        Assert.Equal("Daily", a1.WorkMode);
        Assert.True(a1.Created);

        var assistant2 = await normalClient.PostAsync("/api/gateway/session/daily-assistant", null);
        assistant2.EnsureSuccessStatusCode();
        var a2 = await assistant2.Content.ReadFromJsonAsync<SessionBootstrapResponse>();
        Assert.Equal(a1.SessionId, a2!.SessionId);
        Assert.False(a2.Created);

        // Reserved "日常助手" cannot be deleted or renamed
        var delAssistant = await normalClient.DeleteAsync($"/api/gateway/session/{a1.SessionId}");
        Assert.Equal(HttpStatusCode.BadRequest, delAssistant.StatusCode);

        // 6. OpenLocalWorkspace against existing Daily workspace path -> blocked (400 managed path denied / 409 conflict)
        var dailyWorkspacePath = a1.WorkspacePath;
        var openDailyResp = await controlClient.PostAsJsonAsync("/api/gateway/workspaces", new OpenLocalWorkspaceRequest(dailyWorkspacePath));
        Assert.True(
            openDailyResp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict,
            $"Expected 400 or 409, got {openDailyResp.StatusCode}: {await openDailyResp.Content.ReadAsStringAsync()}");

        // Development session still visible as Development in snapshot
        var devSnap = await normalClient.GetFromJsonAsync<SessionSnapshotDto>($"/api/gateway/session/{devSessionId}/snapshot");
        Assert.Equal("Development", devSnap!.Session.WorkMode);
    }

    [Fact]
    public async Task PlanModeEndpoint_ShouldRequireControlPlaneToExit_AndEnforceCasVersion()
    {
        var llm = new FakeStreamingLlmExecutor((_, _) => [new ChatResponseUpdate(ChatRole.Assistant, "ok")]);
        await using var host = await StartHostAsync(llm);
        using var normalClient = host.CreateNormalClient();
        using var controlClient = host.CreateControlClient();

        var created = await (await normalClient.PostAsync("/api/gateway/session?name=PlanCas&workMode=daily", null))
            .Content.ReadFromJsonAsync<Dictionary<string, string>>();
        var sessionId = created!["sessionId"];

        // Normal client can enter Plan Mode
        var enterResp = await normalClient.PostAsJsonAsync($"/api/gateway/session/{sessionId}/plan-mode", new UpdatePlanModeRequest(true, Reason: "inspect first"));
        enterResp.EnsureSuccessStatusCode();
        var entered = await enterResp.Content.ReadFromJsonAsync<PlanModeResponse>();
        Assert.True(entered!.PlanModeActive);
        Assert.Equal(2, entered.PlanModeVersion);

        // Normal client attempting to exit Plan Mode gets 403 Forbidden
        var normalExitResp = await normalClient.PostAsJsonAsync(
            $"/api/gateway/session/{sessionId}/plan-mode",
            new UpdatePlanModeRequest(false, ExpectedPlanModeVersion: entered.PlanModeVersion));
        Assert.Equal(HttpStatusCode.Forbidden, normalExitResp.StatusCode);

        // Control plane with stale version gets 409 Conflict
        var staleExitResp = await controlClient.PostAsJsonAsync(
            $"/api/gateway/session/{sessionId}/plan-mode",
            new UpdatePlanModeRequest(false, ExpectedPlanModeVersion: 1));
        Assert.Equal(HttpStatusCode.Conflict, staleExitResp.StatusCode);

        // Control plane with matching CAS version exits cleanly
        var controlExitResp = await controlClient.PostAsJsonAsync(
            $"/api/gateway/session/{sessionId}/plan-mode",
            new UpdatePlanModeRequest(false, ExpectedPlanModeVersion: entered.PlanModeVersion, Reason: "confirmed"));
        controlExitResp.EnsureSuccessStatusCode();
        var exited = await controlExitResp.Content.ReadFromJsonAsync<PlanModeResponse>();
        Assert.False(exited!.PlanModeActive);
        Assert.Equal(3, exited.PlanModeVersion);
    }

    [Fact]
    public async Task DailySession_ToolSurface_ShouldExposeDailyToolsAndRunShell_AndDropThemAfterEnterPlanMode()
    {
        var roundsTools = new ConcurrentQueue<IReadOnlyList<string>>();
        var systemPrompts = new ConcurrentQueue<string>();
        var enableSkillsFlags = new ConcurrentQueue<bool>();
        var round = 0;

        var llm = new FakeStreamingLlmExecutor((request, _) =>
        {
            var r = Interlocked.Increment(ref round);
            var names = (request.Options?.Tools ?? []).OfType<AIFunction>().Select(t => t.Name).ToArray();
            roundsTools.Enqueue(names);
            systemPrompts.Enqueue(string.Join('\n', request.Messages.Where(m => m.Role == ChatRole.System).Select(m => m.Text)));
            if (request.Options is VllmChatOptions vopts)
            {
                enableSkillsFlags.Enqueue(vopts.EnableSkills);
            }

            if (r == 1)
            {
                return
                [
                    new ChatResponseUpdate(ChatRole.Assistant, [
                        new FunctionCallContent("c-enter-plan", "enter_plan_mode", new Dictionary<string, object?> { ["reason"] = "switch to read only" })
                    ])
                ];
            }

            return [new ChatResponseUpdate(ChatRole.Assistant, "已进入只读规划模式。")];
        });

        await using var host = await StartHostAsync(llm);
        using var normalClient = host.CreateNormalClient();

        var dailyCreated = await (await normalClient.PostAsync("/api/gateway/session?name=DailySurface&workMode=daily", null))
            .Content.ReadFromJsonAsync<Dictionary<string, string>>();
        var dailySessionId = dailyCreated!["sessionId"];

        var devCreated = await (await normalClient.PostAsync("/api/gateway/session?name=DevSurface", null))
            .Content.ReadFromJsonAsync<Dictionary<string, string>>();
        var devSessionId = devCreated!["sessionId"];

        using var scope = host.Services.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<IGatewayMessageProcessor>();

        await processor.ProcessAsync(
            new GatewayMessage
            {
                Source = GatewayMessageSource.UserChat,
                SessionId = dailySessionId,
                UserId = LocalUser.Id,
                Content = "先看看工具面，再进入计划模式"
            },
            _ => ValueTask.CompletedTask,
            CancellationToken.None);

        var captured = roundsTools.ToArray();
        Assert.True(captured.Length >= 2);
        var round1 = captured[0];
        var round2 = captured[1];

        // Round 1 (Daily, !PlanModeActive): run_shell + list_authorized_directory present; NO dev tools
        Assert.Contains("run_shell", round1, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("list_authorized_directory", round1, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("enter_plan_mode", round1, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("start_next_task", round1, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("spawn_worker", round1, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("create_session_plan", round1, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("apply_patch", round1, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("exec_cmd", round1, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("ui_show_diff", round1, StringComparer.OrdinalIgnoreCase);
        Assert.All(systemPrompts, prompt => Assert.DoesNotContain("是否需要我生成一份修复计划？", prompt, StringComparison.Ordinal));

        // EnableSkills must be false in Daily mode
        Assert.All(enableSkillsFlags, flag => Assert.False(flag));

        // Round 2 (immediately after enter_plan_mode): run_shell MUST be dropped monotonically
        Assert.DoesNotContain("run_shell", round2, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("list_authorized_directory", round2, StringComparer.OrdinalIgnoreCase);

        // Development main chat shares the same shell and drops it in Plan Mode.
        roundsTools.Clear();
        systemPrompts.Clear();
        Interlocked.Exchange(ref round, 0);
        await processor.ProcessAsync(
            new GatewayMessage
            {
                Source = GatewayMessageSource.UserChat,
                SessionId = devSessionId,
                UserId = LocalUser.Id,
                Content = "只分析项目的文件列表缺陷，先不要修改源码"
            },
            _ => ValueTask.CompletedTask,
            CancellationToken.None);
        var devRounds = roundsTools.ToArray();
        Assert.True(devRounds.Length >= 2);
        Assert.Contains("run_shell", devRounds[0], StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("exec_cmd", devRounds[0], StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("run_shell", devRounds[1], StringComparer.OrdinalIgnoreCase);
        Assert.Contains("是否需要我生成一份修复计划？", systemPrompts.First(), StringComparison.Ordinal);
        Assert.Contains("同意生成计划不等于批准执行", systemPrompts.First(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerCompletionPublishesOnlyTheCurrentAttemptToItsConversation(bool supersededDuringSummary)
    {
        const string summary = "修复已完成，7 项测试通过。";
        var notificationInput = new List<string>();
        var llm = new FakeStreamingLlmExecutor((request, _) =>
        {
            notificationInput.AddRange(request.Messages.Select(message => message.Text));
            return [new ChatResponseUpdate(ChatRole.Assistant, summary)];
        });
        await using var host = await StartHostAsync(llm);
        using var scope = host.Services.CreateScope();
        var chat = scope.ServiceProvider.GetRequiredService<CodexFlow.Application.IChatService>();
        var session = await chat.CreateSession(LocalUser.Id, "Development repair");
        var conversation = await chat.CreateConversationInSession(LocalUser.Id, session);
        var processor = scope.ServiceProvider.GetRequiredService<IGatewayMessageProcessor>();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobStore>();
        var job = new BackgroundJob
        {
            JobType = "ForgeWorker", SessionId = session, TaskId = "repair",
            Status = BackgroundJobStatus.Completed, Attempt = 2, NotificationStatus = NotificationStatus.Suppressed
        };
        await jobs.CreateAsync(job, new JobCheckpoint { JobId = job.JobId, CurrentStep = "Completed", Attempt = job.Attempt },
            new OutboxEvent { JobId = job.JobId, EventType = "JobCreated" }, TestContext.Current.CancellationToken);
        var events = new List<GatewaySseEvent>();
        var changedAttempt = false;

        await processor.ProcessAsync(new GatewayMessage
        {
            Source = GatewayMessageSource.TaskCompleted,
            SessionId = session,
            ConversationId = conversation,
            UserId = LocalUser.Id,
            TaskId = "repair",
            Content = "后台作业已完成",
            Meta = new() { JobId = job.JobId, OutcomeAttempt = 2, SingleTaskOnly = true }
        }, async evt =>
        {
            events.Add(evt);
            if (supersededDuringSummary && !changedAttempt && evt.Type == GatewaySseEventType.Content)
            {
                changedAttempt = true;
                job.Status = BackgroundJobStatus.Queued;
                job.Attempt = 3;
                Assert.Equal(1, await jobs.ApplyTransitionsAsync([
                    new JobTransition(JobTransitionKind.Retry, job, BackgroundJobStatus.Completed, null, 2,
                        new OutboxEvent { JobId = job.JobId, EventType = "JobRetried" })
                ], TestContext.Current.CancellationToken));
            }
        }, CancellationToken.None);

        Assert.Contains(notificationInput, prompt => prompt.Contains("当前是第 3 次运行", StringComparison.Ordinal));
        Assert.Contains(notificationInput, prompt => prompt.Contains("只有宿主的独立验收回执", StringComparison.Ordinal));
        if (supersededDuringSummary)
        {
            Assert.True(changedAttempt);
            Assert.DoesNotContain(events, evt => evt.Type == GatewaySseEventType.SystemMessage);
            Assert.Empty(await chat.GetConversationMessages(conversation));
            return;
        }

        var saved = Assert.Single(await chat.GetConversationMessages(conversation));
        Assert.Equal(summary, saved.AiContent);
        var notice = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(
            Assert.Single(events, evt => evt.Type == GatewaySseEventType.SystemMessage).Payload);
        Assert.Equal("worker_completion_summary", notice["noticeType"]);
        Assert.Equal(2, notice["attempt"]);
        Assert.Equal(conversation, notice["conversationId"]);
        Assert.Equal(saved.Id + "_a", notice["messageId"]);
        Assert.Equal(summary, notice["content"]);
    }

    [Theory]
    [InlineData("daily")]
    [InlineData("development")]
    public async Task MainChat_RunShell_EndToEndApprovalAndScriptEndpoint_ShouldVerifyControlPlaneAndRun(string workMode)
    {
        var round = 0;
        var toolOutputs = new ConcurrentQueue<string>();

        var llm = new FakeStreamingLlmExecutor((request, _) =>
        {
            foreach (var msg in request.Messages.Where(m => m.Role == ChatRole.Tool))
            {
                foreach (var fr in msg.Contents.OfType<FunctionResultContent>())
                {
                    toolOutputs.Enqueue(fr.Result?.ToString() ?? string.Empty);
                }
            }

            if (Interlocked.Increment(ref round) == 1)
            {
                var shellChoice = OperatingSystem.IsWindows() ? "powershell" : "sh";
                return
                [
                    new ChatResponseUpdate(ChatRole.Assistant, [
                        new FunctionCallContent("c-shell-1", "run_shell", new Dictionary<string, object?>
                        {
                            ["script"] = "echo daily_shell_ok",
                            ["shell"] = shellChoice
                        })
                    ])
                ];
            }

            return [new ChatResponseUpdate(ChatRole.Assistant, "脚本已执行完成。")];
        });

        await using var host = await StartHostAsync(llm);
        using var normalClient = host.CreateNormalClient();
        using var controlClient = host.CreateControlClient();

        var created = await (await normalClient.PostAsync($"/api/gateway/session?name=ShellE2E&workMode={workMode}", null))
            .Content.ReadFromJsonAsync<Dictionary<string, string>>();
        var sessionId = created!["sessionId"];

        using var scope = host.Services.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<IGatewayMessageProcessor>();
        var broker = scope.ServiceProvider.GetRequiredService<IExecutionApprovalBroker>();
        var events = new ConcurrentQueue<GatewaySseEvent>();

        var runTask = processor.ProcessAsync(
            new GatewayMessage
            {
                Source = GatewayMessageSource.UserChat,
                SessionId = sessionId,
                UserId = LocalUser.Id,
                Content = "运行一下测试脚本"
            },
            evt =>
            {
                events.Enqueue(evt);
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        PendingApprovalItem? pending = null;
        for (var i = 0; i < 80 && pending is null; i++)
        {
            pending = broker.GetPendingApprovals(sessionId).FirstOrDefault();
            if (pending is not null) break;
            if (runTask.IsCompleted)
            {
                await runTask;
                break;
            }
            await Task.Delay(50);
        }

        Assert.True(pending is not null, $"No pending approval captured. ToolOutputs=[{string.Join(" | ", toolOutputs)}]");
        Assert.Equal("run_shell", pending!.Tool);
        Assert.False(string.IsNullOrEmpty(pending.ScriptSha256));
        Assert.Equal(["deny", "allow_once"], pending.AllowedDecisions);

        // Normal client cannot read full script snapshot from control-plane endpoint
        var normalScriptResp = await normalClient.GetAsync($"/api/gateway/approvals/{pending.ApprovalId}/script");
        Assert.Equal(HttpStatusCode.Forbidden, normalScriptResp.StatusCode);

        // Control plane receives full script snapshot with matching SHA-256
        var controlScriptResp = await controlClient.GetAsync($"/api/gateway/approvals/{pending.ApprovalId}/script");
        controlScriptResp.EnsureSuccessStatusCode();
        var snap = await controlScriptResp.Content.ReadFromJsonAsync<PendingApprovalScriptSnapshot>();
        Assert.Equal("echo daily_shell_ok", snap!.ScriptText);
        Assert.Equal(pending.ScriptSha256, snap.ScriptSha256);

        // AllowAlways is refused (400 decision_not_allowed)
        var denyAlwaysResp = await controlClient.PostAsJsonAsync(
            $"/api/gateway/approvals/{pending.ApprovalId}",
            new SubmitExecutionApprovalRequest(pending.RequestDigest, "allow_always"));
        Assert.Equal(HttpStatusCode.BadRequest, denyAlwaysResp.StatusCode);

        // AllowOnce approves and executes inside Local workspace
        var approveOnceResp = await controlClient.PostAsJsonAsync(
            $"/api/gateway/approvals/{pending.ApprovalId}",
            new SubmitExecutionApprovalRequest(pending.RequestDigest, "allow_once"));
        approveOnceResp.EnsureSuccessStatusCode();

        await runTask;

        Assert.Contains(toolOutputs, output => output.Contains("daily_shell_ok", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DevelopmentTaskFailed_CoordinatesFailureWithFilteredToolsAndEmitsPostRetrySummary()
    {
        var round = 0;
        var toolNamesRound1 = new List<string>();
        var toolOutputs = new List<string>();
        const string summary = "已识别失败原因并调整步骤指导（先检查依赖来源后再改对应工程），已重新派发后台作业。";

        string? createdJobId = null;
        var llm = new FakeStreamingLlmExecutor((request, _) =>
        {
            foreach (var msg in request.Messages.Where(m => m.Role == ChatRole.Tool))
            {
                foreach (var fr in msg.Contents.OfType<FunctionResultContent>())
                {
                    toolOutputs.Add(fr.Result?.ToString() ?? string.Empty);
                }
            }

            var currentRound = Interlocked.Increment(ref round);
            if (currentRound == 1)
            {
                toolNamesRound1.AddRange((request.Options?.Tools ?? []).Select(t => t.Name));
                return
                [
                    new ChatResponseUpdate(ChatRole.Assistant, [
                        new FunctionCallContent("call-no-guidance", "retry_failed_task", new Dictionary<string, object?>
                        {
                            ["job_id"] = createdJobId
                        })
                    ])
                ];
            }

            if (currentRound == 2)
            {
                return
                [
                    new ChatResponseUpdate(ChatRole.Assistant, [
                        new FunctionCallContent("call-other-job", "retry_failed_task", new Dictionary<string, object?>
                        {
                            ["job_id"] = "another-job",
                            ["guidance"] = "先核对传递依赖来源。"
                        })
                    ])
                ];
            }

            if (currentRound == 3)
            {
                return
                [
                    new ChatResponseUpdate(ChatRole.Assistant, [
                        new FunctionCallContent("call-with-guidance", "retry_failed_task", new Dictionary<string, object?>
                        {
                            ["job_id"] = createdJobId,
                            ["guidance"] = "先核对 Legacy.Core 传递依赖来源，不要直接升级冲突包。"
                        })
                    ])
                ];
            }

            if (currentRound == 4)
            {
                return
                [
                    new ChatResponseUpdate(ChatRole.Assistant, [
                        new FunctionCallContent("call-second-retry", "retry_failed_task", new Dictionary<string, object?>
                        {
                            ["job_id"] = createdJobId,
                            ["guidance"] = "再次重试"
                        })
                    ])
                ];
            }

            return [new ChatResponseUpdate(ChatRole.Assistant, summary)];
        });

        await using var host = await StartHostAsync(llm, runBackgroundServices: false);
        using var scope = host.Services.CreateScope();
        var chat = scope.ServiceProvider.GetRequiredService<CodexFlow.Application.IChatService>();
        var session = await chat.CreateSession(LocalUser.Id, "DevFailureCoord");
        var conversation = await chat.CreateConversationInSession(LocalUser.Id, session);
        var processor = scope.ServiceProvider.GetRequiredService<IGatewayMessageProcessor>();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobStore>();
        var job = new BackgroundJob
        {
            JobType = "ExploreWorker",
            SessionId = session,
            TaskId = "T4",
            Status = BackgroundJobStatus.Failed,
            Attempt = 0,
            ErrorMessage = "ForgeWorker 报告任务受阻",
            PayloadJson = $$"""{"sessionId":"{{session}}","userId":"{{LocalUser.Id}}","prompt":"原始任务步骤","workerType":"explore"}""",
            ResultPayloadJson = """{"detailCode":"worker_reported_blocked","message":"ForgeWorker 报告任务受阻"}""",
            NotificationStatus = NotificationStatus.Suppressed
        };
        createdJobId = job.JobId;
        await jobs.CreateAsync(job, new JobCheckpoint { JobId = job.JobId, CurrentStep = "Failed", Attempt = job.Attempt },
            new OutboxEvent { JobId = job.JobId, EventType = "JobFailed" }, TestContext.Current.CancellationToken);

        var events = new List<GatewaySseEvent>();
        var failure = new JobFailure(
            "worker_reported_blocked",
            JobFailureKind.Quality,
            JobFailureRemedy.RetryWithGuidance,
            "ForgeWorker 报告任务受阻：依赖冲突",
            [],
            ["工作者自己的说明：需要调整步骤"]);

        await processor.ProcessAsync(new GatewayMessage
        {
            Source = GatewayMessageSource.TaskFailed,
            SessionId = session,
            ConversationId = conversation,
            UserId = LocalUser.Id,
            TaskId = "T4",
            Content = "<task-notification><status>failed</status><summary>worker_reported_blocked</summary></task-notification>",
            Meta = new()
            {
                JobId = job.JobId,
                OutcomeAttempt = 0,
                RetryCount = 0,
                ManualRetryCount = 0,
                MaxRetries = 3,
                TaskResultMessage = "任务 T4 失败",
                Failure = failure
            }
        }, evt =>
        {
            events.Add(evt);
            return ValueTask.CompletedTask;
        }, CancellationToken.None);

        Assert.Contains("read_plan_file", toolNamesRound1, StringComparer.Ordinal);
        Assert.Contains("write_plan_file", toolNamesRound1, StringComparer.Ordinal);
        Assert.Contains("request_plan_approval", toolNamesRound1, StringComparer.Ordinal);
        Assert.Contains("retry_failed_task", toolNamesRound1, StringComparer.Ordinal);
        Assert.Contains("continue_worker", toolNamesRound1, StringComparer.Ordinal);
        Assert.DoesNotContain("start_next_task", toolNamesRound1, StringComparer.Ordinal);
        Assert.DoesNotContain("spawn_worker", toolNamesRound1, StringComparer.Ordinal);
        Assert.DoesNotContain("approve_plan", toolNamesRound1, StringComparer.Ordinal);
        Assert.DoesNotContain("run_shell", toolNamesRound1, StringComparer.Ordinal);

        Assert.Contains(toolOutputs, output => output.Contains("必须提供具体、修改后的步骤指导", StringComparison.Ordinal));
        Assert.Contains(toolOutputs, output => output.Contains("只允许重新派发当前通知对应的失败作业", StringComparison.Ordinal));
        Assert.Contains(toolOutputs, output => output.Contains("已重新排入调度队列", StringComparison.Ordinal));
        Assert.Contains(toolOutputs, output => output.Contains("已重新派发过一次作业", StringComparison.Ordinal));

        var updatedJob = await jobs.FindAsync(job.JobId, TestContext.Current.CancellationToken);
        Assert.NotNull(updatedJob);
        Assert.Equal(BackgroundJobStatus.Queued, updatedJob!.Status);
        Assert.Equal(1, updatedJob.Attempt);
        Assert.Contains("先核对 Legacy.Core 传递依赖来源", updatedJob.PayloadJson, StringComparison.Ordinal);

        var saved = Assert.Single(await chat.GetConversationMessages(conversation));
        Assert.Equal(summary, saved.AiContent);

        var notice = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(
            Assert.Single(events, evt => evt.Type == GatewaySseEventType.SystemMessage).Payload);
        Assert.Equal("worker_failure_summary", notice["noticeType"]);
        Assert.Equal(1, notice["attempt"]);
        Assert.Equal(job.JobId, notice["jobId"]);
        Assert.Equal(conversation, notice["conversationId"]);
        Assert.Equal(saved.Id + "_a", notice["messageId"]);
        Assert.Equal(summary, notice["content"]);
    }

    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(true, 2, false)]
    [InlineData(false, 0, true)]
    public async Task DevelopmentTaskFailed_NonRetryableOrExhausted_HidesRedispatchToolsAndSkipsStaleSummary(
        bool retryableFailure,
        int manualRetryCount,
        bool supersededDuringSummary)
    {
        const string summary = "计划范围需要调整，请审批更新后的计划。";
        var toolNames = new List<string>();
        var llm = new FakeStreamingLlmExecutor((request, _) =>
        {
            if (toolNames.Count == 0)
            {
                toolNames.AddRange((request.Options?.Tools ?? []).Select(t => t.Name));
            }

            return [new ChatResponseUpdate(ChatRole.Assistant, summary)];
        });

        await using var host = await StartHostAsync(llm);
        using var scope = host.Services.CreateScope();
        var chat = scope.ServiceProvider.GetRequiredService<CodexFlow.Application.IChatService>();
        var session = await chat.CreateSession(LocalUser.Id, "DevFailureScope");
        var conversation = await chat.CreateConversationInSession(LocalUser.Id, session);
        var processor = scope.ServiceProvider.GetRequiredService<IGatewayMessageProcessor>();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobStore>();
        var job = new BackgroundJob
        {
            JobType = "ForgeWorker",
            SessionId = session,
            TaskId = "T4",
            Status = BackgroundJobStatus.Failed,
            Attempt = 2,
            NotificationStatus = NotificationStatus.Suppressed
        };
        await jobs.CreateAsync(job, new JobCheckpoint { JobId = job.JobId, CurrentStep = "Failed", Attempt = job.Attempt },
            new OutboxEvent { JobId = job.JobId, EventType = "JobFailed" }, TestContext.Current.CancellationToken);

        var events = new List<GatewaySseEvent>();
        var changedAttempt = false;
        var failure = new JobFailure(
            retryableFailure ? "worker_reported_blocked" : "scope_violation",
            retryableFailure ? JobFailureKind.Quality : JobFailureKind.ScopeBoundary,
            retryableFailure ? JobFailureRemedy.RetryWithGuidance : JobFailureRemedy.ChangePlanOrScope,
            "范围受限",
            retryableFailure ? [] : ["src/Other/Other.csproj"],
            []);

        await processor.ProcessAsync(new GatewayMessage
        {
            Source = GatewayMessageSource.TaskFailed,
            SessionId = session,
            ConversationId = conversation,
            UserId = LocalUser.Id,
            TaskId = "T4",
            Content = "<task-notification><status>failed</status></task-notification>",
            Meta = new()
            {
                JobId = job.JobId,
                OutcomeAttempt = 2,
                RetryCount = 2,
                ManualRetryCount = manualRetryCount,
                MaxRetries = 3,
                TaskResultMessage = "任务 T4 失败",
                Failure = failure
            }
        }, async evt =>
        {
            events.Add(evt);
            if (supersededDuringSummary && !changedAttempt && evt.Type == GatewaySseEventType.Content)
            {
                changedAttempt = true;
                job.Status = BackgroundJobStatus.Queued;
                job.Attempt = 3;
                Assert.Equal(1, await jobs.ApplyTransitionsAsync([
                    new JobTransition(JobTransitionKind.Retry, job, BackgroundJobStatus.Failed, null, 2,
                        new OutboxEvent { JobId = job.JobId, EventType = "JobRetried" })
                ], TestContext.Current.CancellationToken));
            }
        }, CancellationToken.None);

        Assert.Contains("read_plan_file", toolNames, StringComparer.Ordinal);
        Assert.Contains("write_plan_file", toolNames, StringComparer.Ordinal);
        Assert.Contains("request_plan_approval", toolNames, StringComparer.Ordinal);
        Assert.DoesNotContain("retry_failed_task", toolNames, StringComparer.Ordinal);
        Assert.DoesNotContain("continue_worker", toolNames, StringComparer.Ordinal);
        Assert.DoesNotContain("start_next_task", toolNames, StringComparer.Ordinal);

        if (supersededDuringSummary)
        {
            Assert.True(changedAttempt);
            Assert.DoesNotContain(events, evt => evt.Type == GatewaySseEventType.SystemMessage);
            Assert.Empty(await chat.GetConversationMessages(conversation));
            return;
        }

        var saved = Assert.Single(await chat.GetConversationMessages(conversation));
        Assert.Equal(summary, saved.AiContent);
        var notice = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(
            Assert.Single(events, evt => evt.Type == GatewaySseEventType.SystemMessage).Payload);
        Assert.Equal("worker_failure_summary", notice["noticeType"]);
        Assert.Equal(2, notice["attempt"]);
    }

    private Task<P3TestHost> StartHostAsync(ILLMExecutor llmExecutor, bool runBackgroundServices = true)
    {
        var globalSettings = Path.Combine(_root, "global-" + Guid.NewGuid().ToString("N"), "appsettings.json");
        return P3TestHost.StartAsync(
            _root,
            globalSettings,
            ExecutionBackend.Local,
            ExecutionPermissionMode.Ask,
            configureServices: (services, configuration) =>
            {
                services.AddHttpClient();
                services.AddSingleton(Mock.Of<IChatClient>());
                services.AddCodexFlowRuntime(configuration);
                if (!runBackgroundServices)
                {
                    services.RemoveAll<IHostedService>();
                }
                services.AddScoped<ILLMExecutor>(_ => llmExecutor);
            });
    }

    private sealed class FakeStreamingLlmExecutor(
        Func<LLMExecutionRequest, CancellationToken, IReadOnlyList<ChatResponseUpdate>> responder) : ILLMExecutor
    {
        public Task<ChatResponse> ExecuteAsync(LLMExecutionRequest request, CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(
            LLMExecutionRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var update in responder(request, ct))
            {
                await Task.Yield();
                yield return update;
            }
        }
    }
}
