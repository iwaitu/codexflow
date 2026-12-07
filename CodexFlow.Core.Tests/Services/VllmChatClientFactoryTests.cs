// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodexFlow.Core.Abstractions;
using CodexFlow.Core.Runtime;
using CodexFlow.Core.Services;
using CodexFlow.Core.Telemetry;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using QreProtocol = CodexFlow.QueryRuntime.Protocol;

namespace CodexFlow.Core.Tests.Services;

public sealed class VllmChatClientFactoryTests
{
    [Theory]
    [InlineData(null, VllmApiMode.ChatCompletions)]
    [InlineData("", VllmApiMode.ChatCompletions)]
    [InlineData("ChatCompletions", VllmApiMode.ChatCompletions)]
    [InlineData("responses", VllmApiMode.Responses)]
    [InlineData("anthropic_messages", VllmApiMode.AnthropicMessages)]
    public void ResolveApiMode_ParsesKnownValues(string? rawValue, VllmApiMode expected)
    {
        var actual = VllmChatClientFactory.ResolveApiMode(rawValue);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Create_GlmFivePointOne_UsesGlmClient()
    {
        using var client = VllmChatClientFactory.Create(
            "https://example.test/apps/anthropic",
            "token",
            "glm-5.1",
            "AnthropicMessages");

        Assert.IsType<VllmGlmChatClient>(client);
    }

    [Fact]
    public void Create_WithUriEndpoint_UsesGlmClient()
    {
        using var client = VllmChatClientFactory.Create(
            new Uri("https://example.test/apps/anthropic"),
            "token",
            "glm-5.1",
            VllmApiMode.AnthropicMessages);

        Assert.IsType<VllmGlmChatClient>(client);
    }

    [Fact]
    public void Create_GeminiWithResponses_Throws()
    {
        var ex = Assert.Throws<NotSupportedException>(() =>
            VllmChatClientFactory.Create(
                "https://example.test/v1",
                "token",
                "google/gemini-3.1-pro-preview",
                "Responses"));

        Assert.Contains("Gemini client does not support", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenAiResponses_SendsReplayedToolArgumentArrays()
    {
        using var handler = new ResponsesCaptureHandler();
        using var httpClient = new HttpClient(handler);
        using var client = VllmChatClientFactory.Create(
            "https://api.openai.com/v1", "token", "gpt-6.1-terra", "Responses", httpClient);
        IDictionary<string, object?> arguments = new Dictionary<string, object?>
        {
            ["command"] = "node",
            ["args"] = new object?[] { "--check", "src/example.js" },
            ["options"] = new Dictionary<string, object?>
            {
                ["flags"] = new object?[] { true, null }
            }
        };

        ChatMessage[] history =
        [
            new(ChatRole.User, "Check this sample file."),
            new(ChatRole.Assistant, [new FunctionCallContent("call_1", "exec_cmd", arguments)]),
            new(ChatRole.Tool, [new FunctionResultContent("call_1", "OK")])
        ];
        var executor = new DefaultLLMExecutor(client, Mock.Of<IMemoryContextAssembler>(), NullLogger<DefaultLLMExecutor>.Instance);
        var runtime = new CodexFlowRuntimeModelClient(executor, new QueryRuntimeRequest
        {
            SessionId = "session-1",
            EntryPoint = QueryLoopEntryPoint.ForgeWorker,
            InitialMessages = history
        }, [], TimeSpan.FromSeconds(5), NullLogger.Instance);
        var modelRequest = new QreProtocol.RuntimeModelRequest(
            new("session-1"), new("turn-1"), new("step:1"),
            QreV2BackedQueryRuntimeEngine.ToProtocolMessages(history), [],
            new(Model: "gpt-6.1-terra"), HistoryVersion: 1);

        var response = new StringBuilder();
        await foreach (var update in runtime.StreamAsync(modelRequest))
        {
            if (update is QreProtocol.RuntimeTextDeltaEvent text)
            {
                response.Append(text.Text);
            }
        }
        Assert.Equal("OK", response.ToString());

        using var request = JsonDocument.Parse(Assert.IsType<string>(handler.RequestBody));
        var call = Assert.Single(request.RootElement.GetProperty("input").EnumerateArray(),
            item => item.TryGetProperty("type", out var type) && type.GetString() == "function_call");
        using var argumentJson = JsonDocument.Parse(Assert.IsType<string>(call.GetProperty("arguments").GetString()));
        var json = argumentJson.RootElement;

        Assert.Equal("node", json.GetProperty("command").GetString());
        Assert.Equal("--check", json.GetProperty("args")[0].GetString());
        Assert.Equal("src/example.js", json.GetProperty("args")[1].GetString());
        var flags = json.GetProperty("options").GetProperty("flags");
        Assert.True(flags[0].GetBoolean());
        Assert.Equal(JsonValueKind.Null, flags[1].ValueKind);
    }

    [Fact]
    public void NormalizeToolContent_AllowsAotSerializationWithoutReflection()
    {
        var aotOptions = new JsonSerializerOptions { TypeInfoResolver = StrictAotToolJsonContext.Default };

        var rawCall = new FunctionCallContent(
            "call_raw",
            "exec_cmd",
            new Dictionary<string, object?>
            {
                ["args"] = new object?[] { "--flag", new Dictionary<string, object?> { ["nested"] = new object?[] { 1, true, null } } },
                ["tags"] = new[] { "alpha", "beta" },
                ["list"] = new List<object?> { "one", 2L }
            });
        var rawResult = new FunctionResultContent(
            "call_raw",
            new object?[] { "ok", new Dictionary<string, object?> { ["count"] = 2 } });

        Assert.Throws<NotSupportedException>(() => JsonSerializer.Serialize(rawCall.Arguments!["args"], typeof(object), aotOptions));
        Assert.Throws<NotSupportedException>(() => JsonSerializer.Serialize(rawResult.Result, typeof(object), aotOptions));

        var normalizedCallMsg = ExecutorChatClientBridge.NormalizeToolContent(new ChatMessage(ChatRole.Assistant, [rawCall]));
        var normalizedResultMsg = ExecutorChatClientBridge.NormalizeToolContent(new ChatMessage(ChatRole.Tool, [rawResult]));

        var normalizedCall = Assert.IsType<FunctionCallContent>(Assert.Single(normalizedCallMsg.Contents));
        var normalizedResult = Assert.IsType<FunctionResultContent>(Assert.Single(normalizedResultMsg.Contents));

        var callArgsJson = JsonSerializer.Serialize(normalizedCall.Arguments!["args"], typeof(object), aotOptions);
        var tagsJson = JsonSerializer.Serialize(normalizedCall.Arguments["tags"], typeof(object), aotOptions);
        var listJson = JsonSerializer.Serialize(normalizedCall.Arguments["list"], typeof(object), aotOptions);
        var resultJson = JsonSerializer.Serialize(normalizedResult.Result, typeof(object), aotOptions);

        Assert.Equal("""["--flag",{"nested":[1,true,null]}]""", callArgsJson);
        Assert.Equal("""["alpha","beta"]""", tagsJson);
        Assert.Equal("""["one",2]""", listJson);
        Assert.Equal("""["ok",{"count":2}]""", resultJson);
    }

    [Theory]
    [InlineData(VllmApiMode.Responses)]
    [InlineData(VllmApiMode.ChatCompletions)]
    public async Task RuntimeToolExecution_WithObjectArrayAndFileWrite_ReplaysAndCompletesCleanly(VllmApiMode apiMode)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "cf-vllm-replay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var handler = new MultiTurnToolHandler(apiMode);
            using var httpClient = new HttpClient(handler);
            using var client = VllmChatClientFactory.Create(
                "https://api.openai.com/v1", "token", "gpt-6.1-terra", apiMode, httpClient);

            object?[]? observedItems = null;
            var inspectTool = AIFunctionFactory.Create(
                (object[] items, Dictionary<string, object?>? options) =>
                {
                    observedItems = items;
                    return new object?[] { "inspected", items.Length, options?["strict"] };
                },
                "batch_inspect",
                "Inspect packages with nested JSON array arguments.");
            var writeTool = AIFunctionFactory.Create(
                (string path, string content) =>
                {
                    var full = Path.Combine(tempDir, path);
                    File.WriteAllText(full, content);
                    return "wrote:" + path;
                },
                "write_patch",
                "Write a file patch to disk.");

            var executor = new DefaultLLMExecutor(client, Mock.Of<IMemoryContextAssembler>(), NullLogger<DefaultLLMExecutor>.Instance);
            var engine = new QreV2BackedQueryRuntimeEngine(
                executor, contextWindowManager: null, telemetry: null, NullLogger<QreV2BackedQueryRuntimeEngine>.Instance);
            var sink = new NullEventSink();

            var result = await engine.ExecuteAsync(new QueryRuntimeRequest
            {
                SessionId = "session-replay",
                EntryPoint = QueryLoopEntryPoint.ForgeWorker,
                InitialMessages = [new ChatMessage(ChatRole.User, "Inspect and patch Directory.Packages.props.")],
                AvailableTools = [inspectTool, writeTool],
                MaxRounds = 4
            }, sink);

            Assert.True(result.TerminationReason == QueryTerminationReason.Normal,
                $"{result.TerminationReason}: {result.TerminalDetailCode} {result.TerminalDetailMessage}");
            Assert.Equal("PATCH_APPLIED", result.FinalText);
            Assert.NotNull(observedItems);
            Assert.Equal(2, observedItems!.Length);

            var patchedPath = Path.Combine(tempDir, "Directory.Packages.props");
            Assert.True(File.Exists(patchedPath));
            Assert.Equal("<Project><ItemGroup /></Project>", File.ReadAllText(patchedPath));

            Assert.Equal(2, handler.RequestBodies.Count);
            using var secondReq = JsonDocument.Parse(handler.RequestBodies[1]);
            if (apiMode == VllmApiMode.Responses)
            {
                var replayedCall = Assert.Single(secondReq.RootElement.GetProperty("input").EnumerateArray(),
                    item => item.TryGetProperty("type", out var t) && t.GetString() == "function_call" &&
                            item.TryGetProperty("name", out var n) && n.GetString() == "batch_inspect");
                using var replayedArgs = JsonDocument.Parse(replayedCall.GetProperty("arguments").GetString()!);
                Assert.Equal("ImageSharp", replayedArgs.RootElement.GetProperty("items")[0].GetString());
                Assert.Equal("3.2.0", replayedArgs.RootElement.GetProperty("items")[1].GetProperty("version").GetString());
            }
            else
            {
                var assistantMsg = Assert.Single(secondReq.RootElement.GetProperty("messages").EnumerateArray(),
                    msg => msg.TryGetProperty("role", out var r) && r.GetString() == "assistant" &&
                           msg.TryGetProperty("tool_calls", out _));
                var replayedCall = Assert.Single(assistantMsg.GetProperty("tool_calls").EnumerateArray(),
                    tc => tc.GetProperty("function").GetProperty("name").GetString() == "batch_inspect");
                using var replayedArgs = JsonDocument.Parse(replayedCall.GetProperty("function").GetProperty("arguments").GetString()!);
                Assert.Equal("ImageSharp", replayedArgs.RootElement.GetProperty("items")[0].GetString());
                Assert.Equal("3.2.0", replayedArgs.RootElement.GetProperty("items")[1].GetProperty("version").GetString());
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class NullEventSink : IQueryRuntimeEventSink
    {
        public bool IsEnabled(QueryRuntimeEventType eventType) => false;
        public ValueTask OnEventAsync(QueryRuntimeEvent runtimeEvent) => ValueTask.CompletedTask;
    }

    private sealed class MultiTurnToolHandler(VllmApiMode mode) : HttpMessageHandler
    {
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var turn = RequestBodies.Count;
            const string inspectArgs = """{"items":["ImageSharp",{"version":"3.2.0","flags":[true,null]}],"options":{"strict":true}}""";
            const string writeArgs = """{"path":"Directory.Packages.props","content":"<Project><ItemGroup /></Project>"}""";

            string sse;
            if (mode == VllmApiMode.Responses)
            {
                sse = turn == 1
                    ? string.Join("\n\n",
                        "data: " + JsonSerializer.Serialize(new
                        {
                            type = "response.output_item.added",
                            output_index = 0,
                            item = new { id = "fc_1", type = "function_call", call_id = "call_inspect", name = "batch_inspect", arguments = "" }
                        }),
                        "data: " + JsonSerializer.Serialize(new
                        {
                            type = "response.function_call_arguments.delta",
                            output_index = 0,
                            delta = inspectArgs
                        }),
                        "data: " + JsonSerializer.Serialize(new
                        {
                            type = "response.output_item.done",
                            output_index = 0,
                            item = new { id = "fc_1", type = "function_call", call_id = "call_inspect", name = "batch_inspect", arguments = inspectArgs }
                        }),
                        "data: " + JsonSerializer.Serialize(new
                        {
                            type = "response.output_item.added",
                            output_index = 1,
                            item = new { id = "fc_2", type = "function_call", call_id = "call_write", name = "write_patch", arguments = "" }
                        }),
                        "data: " + JsonSerializer.Serialize(new
                        {
                            type = "response.function_call_arguments.delta",
                            output_index = 1,
                            delta = writeArgs
                        }),
                        "data: " + JsonSerializer.Serialize(new
                        {
                            type = "response.output_item.done",
                            output_index = 1,
                            item = new { id = "fc_2", type = "function_call", call_id = "call_write", name = "write_patch", arguments = writeArgs }
                        }),
                        "data: " + JsonSerializer.Serialize(new
                        {
                            type = "response.completed",
                            response = new
                            {
                                id = "resp_1",
                                status = "completed",
                                output = new object[]
                                {
                                    new { id = "fc_1", type = "function_call", call_id = "call_inspect", name = "batch_inspect", arguments = inspectArgs },
                                    new { id = "fc_2", type = "function_call", call_id = "call_write", name = "write_patch", arguments = writeArgs }
                                }
                            }
                        })) + "\n\n"
                    : "data: {\"type\":\"response.output_text.delta\",\"delta\":\"PATCH_APPLIED\"}\n\n" +
                      "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_2\",\"status\":\"completed\",\"output\":[]}}\n\n";
            }
            else
            {
                sse = turn == 1
                    ? "data: " + JsonSerializer.Serialize(new
                    {
                        id = "chatcmpl-1",
                        @object = "chat.completion.chunk",
                        choices = new[]
                        {
                            new
                            {
                                index = 0,
                                delta = new
                                {
                                    role = "assistant",
                                    tool_calls = new[]
                                    {
                                        new { index = 0, id = "call_inspect", type = "function", function = new { name = "batch_inspect", arguments = inspectArgs } },
                                        new { index = 1, id = "call_write", type = "function", function = new { name = "write_patch", arguments = writeArgs } }
                                    }
                                },
                                finish_reason = (string?)null
                            }
                        }
                    }) + "\n\n" +
                    "data: {\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                    "data: [DONE]\n\n"
                    : "data: {\"id\":\"chatcmpl-2\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"PATCH_APPLIED\"},\"finish_reason\":null}]}\n\n" +
                      "data: {\"id\":\"chatcmpl-2\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                      "data: [DONE]\n\n";
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class ResponsesCaptureHandler : HttpMessageHandler
    {
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"type\":\"response.output_text.delta\",\"delta\":\"OK\"}\n\n" +
                    "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_test\",\"status\":\"completed\",\"output\":[]}}\n\n",
                    Encoding.UTF8, "text/event-stream")
            };
        }
    }
}

[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class StrictAotToolJsonContext : JsonSerializerContext;
