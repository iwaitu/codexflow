// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodexFlow.Core.Abstractions;
using CodexFlow.Core.Agents;
using CodexFlow.Core.Gateway;
using CodexFlow.Core.Models;
using Microsoft.Extensions.AI;

namespace CodexFlow.Gateway;

internal sealed class DailySwarm(ILLMExecutor executor, ILogger logger)
{
    internal const string ToolName = "swarm_delegate";
    private const string SendMessage = CodexFlow.Services.Background.WorkerA2a.SendMessage;
    private const int MaxOutputChars = 4000;
    private static readonly JsonSerializerOptions WireJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = SourceGeneratedToolJsonContext.Default
    };

    internal static string? Validate(string[] tasks)
    {
        if (tasks is not { Length: >= 2 and <= 4 } ||
            tasks.Any(static task => string.IsNullOrWhiteSpace(task) || task.Length > 12_000))
        {
            return "请提供 2 到 4 个独立子任务，每项包含任务目标和必要材料，最多 12000 个 UTF-16 字符。";
        }

        return null;
    }

    internal async Task<Reply[]> DelegateAsync(string[] tasks, string[] labels, Func<GatewaySseEvent, ValueTask> emit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var batchId = "swarm:" + NewId();
        var items = new JsonArray();
        for (var i = 0; i < tasks.Length; i++)
        {
            var label = labels.Length == tasks.Length ? labels[i] : string.Empty;
            items.Add((JsonNode)new JsonObject
            {
                ["label"] = !string.IsNullOrWhiteSpace(label) && label.Length <= 36 && !label.Any(char.IsControl) &&
                    !label.Contains('\u2028') && !label.Contains('\u2029') ? label.Trim() : string.Empty,
                ["state"] = "running"
            });
        }

        var progress = new JsonObject { ["kind"] = "swarm_progress", ["version"] = 1, ["items"] = items };
        var seq = 0;
        ValueTask PublishAsync()
        {
            progress["seq"] = ++seq;
            return emit(new GatewaySseEvent
            {
                Type = GatewaySseEventType.ToolOutput,
                Payload = new Dictionary<string, object?>
                {
                    ["type"] = "tool_output", ["tool"] = ToolName, ["commandTaskId"] = batchId,
                    ["stdout"] = progress.ToJsonString(WireJson)
                }
            });
        }

        await PublishAsync();
        // Serialize only the snapshot updates. Dispatch remains concurrent and WhenAll retains input order.
        using var updates = new SemaphoreSlim(1);
        async Task<Reply> RunAsync(string task, int index)
        {
            var state = "failed";
            try
            {
                var reply = await DispatchAsync(CreateRequest(task).ToJsonString(WireJson), ct);
                state = reply.Succeeded ? "completed" : "failed";
                return reply;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                state = "cancelled";
                throw;
            }
            finally
            {
                await updates.WaitAsync(CancellationToken.None);
                try
                {
                    items[index]!["state"] = state;
                    await PublishAsync();
                }
                finally
                {
                    updates.Release();
                }
            }
        }

        return await Task.WhenAll(tasks.Select(RunAsync));
    }

    internal static string FormatReplies(Reply[] replies)
        => new JsonArray(replies.Select(static reply => (JsonNode)reply.Envelope).ToArray()).ToJsonString(WireJson);

    // The JSON-RPC request stays private to the host. The model supplies task text, never a destination or message metadata.
    private static JsonObject CreateRequest(string task)
        => new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = NewId(),
            ["method"] = SendMessage,
            ["params"] = new JsonObject
            {
                ["message"] = new JsonObject
                {
                    ["messageId"] = NewId(),
                    ["role"] = "ROLE_USER",
                    ["parts"] = TextParts(task)
                },
                ["configuration"] = new JsonObject { ["returnImmediately"] = false }
            }
        };

    private async Task<Reply> DispatchAsync(string requestJson, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var request = JsonNode.Parse(requestJson)!.AsObject();
        if (request["method"]!.GetValue<string>() != SendMessage)
        {
            throw new InvalidOperationException("Unsupported local A2A operation.");
        }

        var taskId = NewId();
        var contextId = NewId();
        var messageText = request["params"]!["message"]!["parts"]![0]!["text"]!.GetValue<string>();
        var options = new ChatOptions { MaxOutputTokens = 1600 };
        var execution = new LLMExecutionRequest(
            [
                new ChatMessage(ChatRole.System, "你是主会话委派的独立分析子代理。依据提供的材料完成分析，给出结论、依据和不确定项。你没有工具访问权限，不要声称执行了外部检索或操作。"),
                new ChatMessage(ChatRole.User, messageText)
            ],
            options,
            MemoryInjectionScenario.Chat,
            Session: null,
            Caller: nameof(DailySwarm));

        var text = new StringBuilder();
        UsageDetails? usage = null;
        string? error = null;
        var truncated = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            await foreach (var update in executor.StreamAsync(execution, timeout.Token).WithCancellation(timeout.Token))
            {
                timeout.Token.ThrowIfCancellationRequested();
                foreach (var part in update.Contents)
                {
                    if (part is UsageContent usageContent)
                    {
                        usage = usageContent.Details;
                    }
                    else if (part is TextContent content && update is not ReasoningChatResponseUpdate { Thinking: true })
                    {
                        var count = Math.Min(content.Text.Length, MaxOutputChars - text.Length);
                        text.Append(content.Text.AsSpan(0, count));
                        truncated |= count < content.Text.Length;
                    }
                }
            }

            timeout.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text.ToString()))
            {
                error = "子代理没有返回分析文本。";
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            error = "子代理分析超时。";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Swarm task {TaskId} failed ({ErrorType}).", taskId, ex.GetType().Name);
            error = "子代理模型调用失败。";
        }

        ct.ThrowIfCancellationRequested();
        var status = new JsonObject { ["state"] = error is null ? "TASK_STATE_COMPLETED" : "TASK_STATE_FAILED" };
        var task = new JsonObject { ["id"] = taskId, ["contextId"] = contextId, ["status"] = status };
        if (error is null)
        {
            if (truncated)
            {
                text.Append("\n[结果已截断]");
            }

            task["artifacts"] = new JsonArray(new JsonObject
            {
                ["artifactId"] = NewId(),
                ["name"] = "analysis",
                ["parts"] = TextParts(text.ToString())
            });
        }
        else
        {
            status["message"] = new JsonObject
            {
                ["messageId"] = NewId(),
                ["role"] = "ROLE_AGENT",
                ["contextId"] = contextId,
                ["taskId"] = taskId,
                ["parts"] = TextParts(error)
            };
        }

        return new Reply(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = request["id"]!.DeepClone(),
            ["result"] = new JsonObject { ["task"] = task }
        }, usage, error is null);
    }

    private static JsonArray TextParts(string text) => new(new JsonObject { ["text"] = text });

    private static string NewId() => Guid.NewGuid().ToString("N");

    internal sealed record Reply(JsonObject Envelope, UsageDetails? Usage, bool Succeeded);
}

internal sealed class DailySwarmTool(Func<string[], string[], CancellationToken, Task<string>> run) : AIFunction
{
    private static readonly JsonElement Schema = JsonSerializer.Deserialize(
        """{"type":"object","properties":{"tasks":{"type":"array","minItems":2,"maxItems":4,"items":{"type":"string","maxLength":12000}},"labels":{"type":"array","minItems":2,"maxItems":4,"items":{"type":"string","maxLength":36},"description":"与 tasks 一一对应的简短进度卡标题，例如时间核对、物资核对。"}},"required":["tasks"],"additionalProperties":false}""",
        SourceGeneratedToolJsonContext.Default.JsonElement);

    public override string Name => DailySwarm.ToolName;
    public override string Description => "并行委派 2 到 4 个独立文本分析任务，按输入顺序返回 A2A 任务状态及产物。tasks 为任务文本数组，每项需包含分析所需材料。";
    public override JsonElement JsonSchema => Schema;
    public override JsonSerializerOptions JsonSerializerOptions => SourceGeneratedToolJsonContext.Default.Options;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        return await run(ReadStrings("tasks"), ReadStrings("labels"), cancellationToken).ConfigureAwait(false);

        string[] ReadStrings(string name) => arguments.GetValueOrDefault(name) switch
        {
            object[] items when items.All(static item => item is string) => items.Cast<string>().ToArray(),
            JsonElement { ValueKind: JsonValueKind.Array } json when json.EnumerateArray().All(static item => item.ValueKind == JsonValueKind.String)
                => json.Deserialize(SourceGeneratedToolJsonContext.Default.StringArray) ?? [],
            _ => []
        };

    }
}
