// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CodexFlow.Core.Services;

/// <summary>Enforces the subscription route's streaming/stateless contract for existing IChatClient callers.</summary>
public sealed class ChatGptPlanHttpHandler(ChatGptConnectionService connection, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private static readonly string[] UnsupportedFields = ["background", "conversation", "max_output_tokens", "max_tool_calls",
        "metadata", "moderation", "multi_agent", "prompt", "prompt_cache_retention", "safety_identifier", "temperature",
        "top_logprobs", "top_p", "truncation", "user", "previous_response_id"];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Never attach a user's OAuth credential to configurable provider URLs or redirects.
        if (request.RequestUri?.AbsoluteUri != ChatGptConnectionService.Resource + "/responses")
            throw new InvalidOperationException("ChatGPT plan requests must use the public Responses endpoint.");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            await connection.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false));
        var body = JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var streaming = body.Value<bool?>("stream") == true;
        body["store"] = false;
        body["stream"] = true;
        foreach (var key in UnsupportedFields) body.Remove(key);
        if (body["input"] is JValue value && value.Type == JTokenType.String)
            body["input"] = new JArray(new JObject { ["role"] = "user", ["content"] = value.ToString() });
        if (body["input"] is JArray input)
            foreach (var item in input.OfType<JObject>())
            {
                if (item.Value<string>("role") == "system") item["role"] = "developer";
                if (item.Value<string>("type") is "function_call" or "custom_tool_call") item["namespace"] = "codexflow";
            }
        if (body["tools"] is JArray tools)
        {
            if (body["tool_choice"] is JObject choice && choice.Value<string>("type") is "function" or "custom")
            {
                var selected = tools.OfType<JObject>().SingleOrDefault(t =>
                    t.Value<string>("type") == choice.Value<string>("type") &&
                    t.Value<string>("name") == choice.Value<string>("name"));
                if (selected is not null)
                {
                    // A flat named choice cannot address a function after it is moved into a namespace.
                    // Expose only the requested tool for this round, and require a single invocation.
                    selected.Remove();
                    tools.Clear();
                    tools.Add(selected);
                    body["tool_choice"] = "required";
                    body["parallel_tool_calls"] = false;
                }
            }

            var local = tools.OfType<JObject>().Where(t => t.Value<string>("type") is "function" or "custom").ToArray();
            foreach (var tool in local) tool.Remove();
            if (local.Length > 0) tools.Add(new JObject { ["type"] = "namespace", ["name"] = "codexflow",
                ["description"] = "Tools executed locally by CodexFlow.", ["tools"] = new JArray(local) });
        }
        request.Content.Dispose();
        request.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return response;
        // Validate terminal events for both streaming and ordinary calls. Buffered callers get the final Responses object.
        var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        if (streaming)
        {
            response.Content = new StreamContent(new CompletedResponseStream(source));
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return response;
        }
        using var reader = new StreamReader(source);
        JObject? completed = null;
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal) || line == "data: [DONE]") continue;
            var item = JObject.Parse(line[6..]);
            var type = item.Value<string>("type");
            if (type is "response.failed" or "response.incomplete" or "error")
                throw new InvalidOperationException("ChatGPT response failed: " + (item["response"]?["error"]?["code"] ?? item["error"]?["code"] ?? type));
            if (type == "response.completed") completed = item["response"] as JObject;
        }
        if (completed is null) throw new InvalidOperationException("ChatGPT stream ended before response.completed.");
        response.Content.Dispose();
        response.Content = new StringContent(completed.ToString(Formatting.None), Encoding.UTF8, "application/json");
        return response;
    }

    // Read complete SSE frames before exposing them so truncated/error streams cannot be reported as successful.
    private sealed class CompletedResponseStream(Stream source) : Stream
    {
        private readonly StreamReader _reader = new(source);
        private byte[] _pending = [];
        private int _position;
        private bool _completed;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0) return 0;
            while (_position == _pending.Length)
            {
                var frame = new StringBuilder();
                string? data = null;
                while (await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
                {
                    frame.Append(line).Append('\n');
                    if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
                    if (line.Length == 0) break;
                }
                if (frame.Length == 0)
                {
                    if (!_completed) throw new IOException("ChatGPT stream ended before response.completed.");
                    return 0;
                }
                if (data is not null && data != "[DONE]")
                {
                    var item = JObject.Parse(data);
                    var type = item.Value<string>("type");
                    if (type is "response.failed" or "response.incomplete" or "error")
                        throw new IOException("ChatGPT response failed: " + (item["response"]?["error"]?["code"] ?? item["error"]?["code"] ?? type));
                    if (type == "response.completed") _completed = true;
                }
                _pending = Encoding.UTF8.GetBytes(frame.ToString());
                _position = 0;
            }
            var count = Math.Min(buffer.Length, _pending.Length - _position);
            _pending.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        protected override void Dispose(bool disposing) { if (disposing) _reader.Dispose(); base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
