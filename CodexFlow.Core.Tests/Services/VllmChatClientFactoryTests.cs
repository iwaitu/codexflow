// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Net;
using System.Text;
using System.Text.Json;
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
