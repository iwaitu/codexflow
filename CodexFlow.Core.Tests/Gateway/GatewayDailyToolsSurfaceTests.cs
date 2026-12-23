// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CodexFlow.Application;
using CodexFlow.Core.Abstractions;
using CodexFlow.Core.Agents;
using CodexFlow.Core.Agents.Tools;
using CodexFlow.Core.Execution;
using CodexFlow.Core.Gateway;
using CodexFlow.Core.Models;
using CodexFlow.Core.Planning.Artifacts;
using CodexFlow.Core.Skills;
using CodexFlow.Gateway;
using CodexFlow.Local;
using CodexFlow.Orchestration.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace CodexFlow.Core.Tests.Gateway;

public sealed class GatewayDailyToolsSurfaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "codexflow-gw-daily-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            LocalExecutionService.TryDeleteDirectory(_root);
        }
    }

    [Fact]
    public async Task SwarmDelegation_ReturnsSuccessfulArtifactAndFailedTaskToMainSession()
    {
        const string skillCallId = "swarm-skill";
        const string callId = "swarm-call";
        const string successTask = "独立分析成本。";
        const string failedTask = "独立分析风险。";
        var subAgentRequests = new ConcurrentQueue<LLMExecutionRequest>();
        var progress = new List<JsonElement>();
        var batchIds = new HashSet<string>();
        string? skillOutput = null;
        string? swarmOutput = null;
        var fakeExecutor = new FakeStreamingLlmExecutor((request, _) =>
        {
            var toolNames = (request.Options?.Tools ?? []).OfType<AIFunction>().Select(tool => tool.Name);
            if (request.Caller == nameof(DailySwarm))
            {
                subAgentRequests.Enqueue(request);
                return request.Messages[1].Text == successTask
                    ? [new ChatResponseUpdate(ChatRole.Assistant, "成本集中在人工复核。")]
                    : throw new InvalidOperationException("Simulated model failure");
            }

            var toolResults = request.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().ToArray();
            var toolResult = toolResults.FirstOrDefault(result => result.CallId == callId);
            if (toolResult is not null)
            {
                swarmOutput = toolResult.Result?.ToString();
                return [new ChatResponseUpdate(ChatRole.Assistant, "已汇总。")];
            }

            Assert.Contains(DailySwarm.ToolName, toolNames);
            var skillResult = toolResults.FirstOrDefault(result => result.CallId == skillCallId);
            if (skillResult is null)
            {
                return
                [
                    new ChatResponseUpdate(ChatRole.Assistant,
                    [
                        new FunctionCallContent(skillCallId, ReadBuiltInSkillTool.ToolName,
                            new Dictionary<string, object?> { ["name"] = BuiltInSkills.SwarmSubAgent })
                    ])
                ];
            }

            skillOutput = skillResult.Result?.ToString();
            return
            [
                new ChatResponseUpdate(ChatRole.Assistant,
                [
                    new FunctionCallContent(callId, DailySwarm.ToolName,
                        new Dictionary<string, object?>
                        {
                            ["tasks"] = new[] { successTask, failedTask },
                            ["labels"] = new[] { "成本核对", "多行\n标题" }
                        })
                ])
            ];
        });

        await using var host = await StartGatewayHostAsync(fakeExecutor, planPermissionModeEnabled: false);
        using var scope = host.Services.CreateScope();
        var chatStore = scope.ServiceProvider.GetRequiredService<IChatService>();
        var sessionId = await chatStore.CreateSession(LocalUser.Id, "Swarm", SessionWorkMode.Daily);
        var processor = scope.ServiceProvider.GetRequiredService<IGatewayMessageProcessor>();
        await processor.ProcessAsync(
            new GatewayMessage
            {
                Source = GatewayMessageSource.UserChat,
                SessionId = sessionId,
                UserId = LocalUser.Id,
                Content = "用 Swarm 子代理并行分析成本和风险。"
            },
            evt =>
            {
                if (evt.Type == GatewaySseEventType.ToolOutput &&
                    evt.Payload is Dictionary<string, object?> payload &&
                    Equals(payload["tool"], DailySwarm.ToolName))
                {
                    batchIds.Add(Assert.IsType<string>(payload["commandTaskId"]));
                    using var snapshot = JsonDocument.Parse(Assert.IsType<string>(payload["stdout"]));
                    progress.Add(snapshot.RootElement.Clone());
                }
                return ValueTask.CompletedTask;
            },
            TestContext.Current.CancellationToken);

        Assert.Contains(BuiltInSkills.All, skill => skill.Id == BuiltInSkills.SwarmSubAgent);
        Assert.Contains(DailySwarm.ToolName, skillOutput, StringComparison.Ordinal);
        Assert.Equal(2, subAgentRequests.Count);
        Assert.All(subAgentRequests, request =>
        {
            Assert.Null(request.Session);
            Assert.Empty(request.Options!.Tools ?? []);
            Assert.Collection(request.Messages,
                system => Assert.Equal(ChatRole.System, system.Role),
                user => Assert.Equal(ChatRole.User, user.Role));
        });

        Assert.NotNull(swarmOutput);
        using var document = JsonDocument.Parse(swarmOutput);
        using var unwrapped = document.RootElement.ValueKind == JsonValueKind.String
            ? JsonDocument.Parse(document.RootElement.GetString()!)
            : null;
        var replies = (unwrapped ?? document).RootElement;
        var completed = replies[0].GetProperty("result").GetProperty("task");
        var failed = replies[1].GetProperty("result").GetProperty("task");
        Assert.Equal("TASK_STATE_COMPLETED", completed.GetProperty("status").GetProperty("state").GetString());
        Assert.Equal("TASK_STATE_FAILED", failed.GetProperty("status").GetProperty("state").GetString());
        Assert.Equal("成本集中在人工复核。",
            completed.GetProperty("artifacts")[0].GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.NotEqual(completed.GetProperty("contextId").GetString(), failed.GetProperty("contextId").GetString());

        Assert.Matches("^swarm:[a-f0-9]{32}$", Assert.Single(batchIds));
        Assert.Equal(new[] { 1, 2, 3 }, progress.Select(p => p.GetProperty("seq").GetInt32()));
        Assert.All(progress, p =>
        {
            Assert.Equal("swarm_progress", p.GetProperty("kind").GetString());
            Assert.Equal(1, p.GetProperty("version").GetInt32());
            Assert.Equal("成本核对", p.GetProperty("items")[0].GetProperty("label").GetString());
            Assert.Equal(string.Empty, p.GetProperty("items")[1].GetProperty("label").GetString());
        });
        Assert.All(progress[0].GetProperty("items").EnumerateArray(), i => Assert.Equal("running", i.GetProperty("state").GetString()));
        Assert.Single(progress[1].GetProperty("items").EnumerateArray(), i => i.GetProperty("state").GetString() == "running");
        Assert.Equal("completed", progress[2].GetProperty("items")[0].GetProperty("state").GetString());
        Assert.Equal("failed", progress[2].GetProperty("items")[1].GetProperty("state").GetString());
    }

    [Fact]
    public async Task SwarmDelegation_PublishesFastSecondResultWhileFirstStillRunning_ThenCancellation()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var fastResultPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshots = new List<JsonElement>();
        var model = new Mock<ILLMExecutor>();
        model.Setup(m => m.StreamAsync(It.IsAny<LLMExecutionRequest>(), It.IsAny<CancellationToken>()))
            .Returns((LLMExecutionRequest r, CancellationToken ct) => Stream(r, ct));
        static async IAsyncEnumerable<ChatResponseUpdate> Stream(
            LLMExecutionRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            if (request.Messages[1].Text == "slow")
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "finished");
        }

        var swarm = new DailySwarm(model.Object, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var run = swarm.DelegateAsync(["slow", "fast"], [], evt =>
        {
            var payload = Assert.IsType<Dictionary<string, object?>>(evt.Payload);
            using var snapshot = JsonDocument.Parse(Assert.IsType<string>(payload["stdout"]));
            snapshots.Add(snapshot.RootElement.Clone());
            if (snapshot.RootElement.GetProperty("items")[1].GetProperty("state").GetString() == "completed")
                fastResultPublished.TrySetResult();
            return ValueTask.CompletedTask;
        }, stop.Token);
        try
        {
            await fastResultPublished.Task.WaitAsync(TimeSpan.FromSeconds(5), stop.Token);
            Assert.False(run.IsCompleted);
            Assert.Equal("running", snapshots[1].GetProperty("items")[0].GetProperty("state").GetString());
        }
        finally
        {
            await stop.CancelAsync();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal("cancelled", snapshots[^1].GetProperty("items")[0].GetProperty("state").GetString());
        Assert.Equal("completed", snapshots[^1].GetProperty("items")[1].GetProperty("state").GetString());
    }

    [Fact]
    public async Task MainSession_ExposesDailySearchAndMemoryToolsByDefault_AndActivatesDeferredDailyToolsViaToolSearch()
    {
        var capturedToolNamesPerRound = new ConcurrentQueue<IReadOnlyList<string>>();
        var capturedToolOutputs = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var round = 0;

        var fakeExecutor = new FakeStreamingLlmExecutor((request, _) =>
        {
            var currentRound = Interlocked.Increment(ref round);
            var toolNames = (request.Options?.Tools ?? [])
                .OfType<AIFunction>()
                .Select(t => t.Name)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            capturedToolNamesPerRound.Enqueue(toolNames);

            foreach (var msg in request.Messages)
            {
                if (msg.Role == ChatRole.Tool)
                {
                    foreach (var result in msg.Contents.OfType<FunctionResultContent>())
                    {
                        capturedToolOutputs[result.CallId ?? Guid.NewGuid().ToString("N")] = result.Result?.ToString() ?? string.Empty;
                    }
                }
            }

            if (currentRound == 1)
            {
                return
                [
                    new ChatResponseUpdate(ChatRole.Assistant, [
                        new FunctionCallContent("call-search-1", "tool_search", new Dictionary<string, object?> { ["query"] = "summary" })
                    ])
                ];
            }

            if (currentRound == 2)
            {
                return
                [
                    new ChatResponseUpdate(ChatRole.Assistant, [
                        new FunctionCallContent("call-cron-list", "cron_list", new Dictionary<string, object?>()),
                        new FunctionCallContent("call-save-summary", "save_project_summary", new Dictionary<string, object?> { ["summary"] = "Daily test summary" }),
                        new FunctionCallContent("call-learn-pref", "user_learn_preference", new Dictionary<string, object?> { ["key"] = "currency", ["value"] = "CNY" })
                    ])
                ];
            }

            return [new ChatResponseUpdate(ChatRole.Assistant, "已完成查询与定时检查。")];
        });

        await using var host = await StartGatewayHostAsync(fakeExecutor, planPermissionModeEnabled: false);

        using var client = host.CreateNormalClient();
        var sessionResp = await client.PostAsync("/api/gateway/session?name=DailyTools", null);
        sessionResp.EnsureSuccessStatusCode();
        var sessionId = (await sessionResp.Content.ReadFromJsonAsync<Dictionary<string, string>>())!["sessionId"];

        using var scope = host.Services.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<IGatewayMessageProcessor>();
        var sessionManager = scope.ServiceProvider.GetRequiredService<CodexSessionManager>();
        var ws = Path.Combine(_root, "ws-daily");
        Directory.CreateDirectory(ws);
        await sessionManager.GetOrCreateSessionAsync(sessionId, LocalUser.Id, ws, (Uri?)null);

        var events = new List<GatewaySseEvent>();
        await processor.ProcessAsync(
            new GatewayMessage
            {
                Source = GatewayMessageSource.UserChat,
                SessionId = sessionId,
                UserId = LocalUser.Id,
                Content = "查询一下今天的黄金价格，并看看定时任务"
            },
            evt =>
            {
                events.Add(evt);
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        var rounds = capturedToolNamesPerRound.ToArray();
        Assert.True(rounds.Length >= 3, $"Expected at least 3 rounds, got {rounds.Length}");

        // Round 1: daily high-frequency tools (including AlwaysOn daily tools like cron_list) are available immediately;
        // deferred tools like save_project_summary await tool_search activation.
        var round1Tools = rounds[0];
        Assert.Contains("web_search", round1Tools, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("fetch_webpage", round1Tools, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("glob", round1Tools, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("user_learn_preference", round1Tools, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("cron_list", round1Tools, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("tool_search", round1Tools, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("save_project_summary", round1Tools, StringComparer.OrdinalIgnoreCase);

        // Round 2: after tool_search("summary"), save_project_summary is available_now=true and present on the tool surface
        var searchEnvelope = Assert.Single(capturedToolOutputs.Values, o => o.Contains("save_project_summary", StringComparison.OrdinalIgnoreCase));
        using var envelopeJson = JsonDocument.Parse(searchEnvelope);
        var innerOutput = envelopeJson.RootElement.GetProperty("output").GetString()!;
        Assert.Contains("\"available_now\":true", innerOutput, StringComparison.OrdinalIgnoreCase);

        var round2Tools = rounds[1];
        Assert.Contains("save_project_summary", round2Tools, StringComparer.OrdinalIgnoreCase);

        // Round 3: cron_list, save_project_summary, and user_learn_preference executed cleanly
        Assert.Contains(capturedToolOutputs.Values, o => o.Contains("cron schedules", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(capturedToolOutputs.Values, o => o.Contains("PROJECT_SUMMARY.md", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(capturedToolOutputs.Values, o => o.Contains("currency", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(events, e => e.Type == GatewaySseEventType.Content);
    }

    [Fact]
    public async Task MainSession_WhenPlanModeActive_KeepsReadOnlyDailyToolsAndBlocksWriteTools()
    {
        IReadOnlyList<string>? capturedRound1Tools = null;

        var fakeExecutor = new FakeStreamingLlmExecutor((request, _) =>
        {
            capturedRound1Tools ??= (request.Options?.Tools ?? [])
                .OfType<AIFunction>()
                .Select(t => t.Name)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            return [new ChatResponseUpdate(ChatRole.Assistant, "已处于只读规划模式。")];
        });

        await using var host = await StartGatewayHostAsync(fakeExecutor, planPermissionModeEnabled: true);

        using var client = host.CreateNormalClient();
        var sessionResp = await client.PostAsync("/api/gateway/session?name=PlanModeTools", null);
        sessionResp.EnsureSuccessStatusCode();
        var sessionId = (await sessionResp.Content.ReadFromJsonAsync<Dictionary<string, string>>())!["sessionId"];

        using var scope = host.Services.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<IGatewayMessageProcessor>();
        var sessionManager = scope.ServiceProvider.GetRequiredService<CodexSessionManager>();
        var ws = Path.Combine(_root, "ws-planmode");
        Directory.CreateDirectory(ws);
        var session = await sessionManager.GetOrCreateSessionAsync(sessionId, LocalUser.Id, ws, (Uri?)null);
        session.Metadata["PlanModeActive"] = "true";
        await sessionManager.UpdateSessionAsync(session);

        await processor.ProcessAsync(
            new GatewayMessage
            {
                Source = GatewayMessageSource.UserChat,
                SessionId = sessionId,
                UserId = LocalUser.Id,
                Content = "帮我查一下相关资料"
            },
            _ => ValueTask.CompletedTask,
            CancellationToken.None);

        Assert.NotNull(capturedRound1Tools);
        Assert.Contains("web_search", capturedRound1Tools!, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("fetch_webpage", capturedRound1Tools!, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("glob", capturedRound1Tools!, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("user_learn_preference", capturedRound1Tools!, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(DailySwarm.ToolName, capturedRound1Tools!, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("write_file", capturedRound1Tools!, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("delete_file", capturedRound1Tools!, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("apply_patch", capturedRound1Tools!, StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("exec_cmd")]
    [InlineData("run_tests")]
    public async Task DevelopmentMainSession_ToolSearchDoesNotExposeWorkerExecution(string toolName)
    {
        const string searchCallId = "worker-execution-search";
        var toolsPerRound = new ConcurrentQueue<string[]>();
        string? searchOutput = null;
        var fakeExecutor = new FakeStreamingLlmExecutor((request, _) =>
        {
            toolsPerRound.Enqueue((request.Options?.Tools ?? []).OfType<AIFunction>().Select(t => t.Name).ToArray());
            if (toolsPerRound.Count == 1)
            {
                return
                [
                    new ChatResponseUpdate(ChatRole.Assistant,
                    [
                        new FunctionCallContent(searchCallId, "tool_search", new Dictionary<string, object?> { ["query"] = toolName })
                    ])
                ];
            }

            searchOutput ??= request.Messages
                .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
                .FirstOrDefault(result => result.CallId == searchCallId)?.Result?.ToString();
            return [new ChatResponseUpdate(ChatRole.Assistant, "已检查工具。")];
        });

        await using var host = await StartGatewayHostAsync(fakeExecutor, planPermissionModeEnabled: false);
        using var client = host.CreateNormalClient();
        using var response = await client.PostAsync("/api/gateway/session?name=DevelopmentTools", null);
        response.EnsureSuccessStatusCode();
        var sessionId = (await response.Content.ReadFromJsonAsync<Dictionary<string, string>>())!["sessionId"];

        using var scope = host.Services.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<IGatewayMessageProcessor>();
        var sessionManager = scope.ServiceProvider.GetRequiredService<CodexSessionManager>();
        var workspace = Directory.CreateDirectory(Path.Combine(_root, "ws-development"));
        var session = await sessionManager.GetOrCreateSessionAsync(sessionId, LocalUser.Id, workspace.FullName, (Uri?)null);
        session.CurrentStage = 3;
        await sessionManager.UpdateSessionAsync(session);

        await processor.ProcessAsync(
            new GatewayMessage
            {
                Source = GatewayMessageSource.UserChat,
                SessionId = sessionId,
                UserId = LocalUser.Id,
                Content = "检查当前回合的工具。"
            },
            _ => ValueTask.CompletedTask,
            CancellationToken.None);

        var rounds = toolsPerRound.ToArray();
        Assert.True(rounds.Length >= 2);
        Assert.Contains("spawn_worker", rounds[0], StringComparer.OrdinalIgnoreCase);
        Assert.All(rounds, names => Assert.DoesNotContain(DailySwarm.ToolName, names, StringComparer.OrdinalIgnoreCase));
        Assert.NotNull(searchOutput);
        using var envelope = JsonDocument.Parse(searchOutput);
        using var output = JsonDocument.Parse(envelope.RootElement.GetProperty("output").GetString()!);
        var match = Assert.Single(output.RootElement.GetProperty("tools").EnumerateArray(),
            row => string.Equals(row.GetProperty("name").GetString(), toolName, StringComparison.OrdinalIgnoreCase));
        Assert.False(match.GetProperty("available_now").GetBoolean());
        Assert.All(rounds, names => Assert.DoesNotContain(toolName, names, StringComparer.OrdinalIgnoreCase));
    }

    private Task<P3TestHost> StartGatewayHostAsync(ILLMExecutor llmExecutor, bool planPermissionModeEnabled)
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
                services.AddScoped<ILLMExecutor>(_ => llmExecutor);
                services.Configure<PlanningOptions>(opts => opts.PlanPermissionModeEnabled = planPermissionModeEnabled);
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
