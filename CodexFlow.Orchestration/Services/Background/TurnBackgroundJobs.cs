// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using System.Text.Json.Nodes;
using CodexFlow.Core.Gateway;
using CodexFlow.Core.Workers;

namespace CodexFlow.Services.Background;

// Only the asynchronous call chain of the user chat that creates a worker may attach it to a reply.
internal sealed class TurnBackgroundJobs : IAsyncDisposable
{
    internal const string Tool = "background_jobs";
    internal const string OriginConversationKey = "originConversationId";
    private const int Limit = 32;
    private static readonly AsyncLocal<TurnBackgroundJobs?> Current = new();
    private readonly TurnBackgroundJobs? _previous = Current.Value;
    private readonly string _sessionId;
    private readonly string _conversationId;
    private readonly string _batch = "jobs:" + Guid.NewGuid().ToString("N");
    private readonly Func<GatewaySseEvent, ValueTask> _emit;
    private readonly JsonArray _ids = [];
    private readonly SemaphoreSlim _gate = new(1);
    private volatile bool _closed;

    internal TurnBackgroundJobs(string sessionId, string conversationId, Func<GatewaySseEvent, ValueTask> emit)
    {
        _sessionId = sessionId;
        _conversationId = conversationId;
        _emit = emit;
        Current.Value = this;
    }

    public ValueTask DisposeAsync()
    {
        // Copied ExecutionContexts may outlive the request; invalidate them as well.
        _closed = true;
        if (Current.Value == this) Current.Value = _previous;
        return DrainAsync();
    }

    private async ValueTask DrainAsync()
    {
        // Finish an in-flight publication before the processor freezes this reply's history.
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
    }

    // ExecuteCoreAsync may be invoked inline by a chat. Work spawned by that worker has its own owner.
    internal static void DetachWorkerExecution() => Current.Value = null;

    internal static string? GetOriginConversationId(string sessionId, string jobType)
        => Current.Value is { _closed: false } turn && turn._sessionId == sessionId &&
           WorkerJobTypes.IsWorkerJobType(jobType) ? turn._conversationId : null;

    internal static Task RecordCreationAsync(string sessionId, string jobType, string jobId)
        => RecordReferenceAsync(sessionId, jobType, jobId);

    internal static Task RecordReferenceAsync(string sessionId, string jobType, string jobId)
        => Current.Value is { _closed: false } turn && turn._sessionId == sessionId &&
           WorkerJobTypes.IsWorkerJobType(jobType) && IsCanonicalId(jobId)
            ? turn.RecordAsync(jobId)
            : Task.CompletedTask;

    private async Task RecordAsync(string id)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_closed || _ids.Count >= Limit || _ids.Any(node => (string?)node == id)) return;
            _ids.Add((JsonNode)JsonValue.Create(id)!);
            await _emit(new GatewaySseEvent
            {
                Type = GatewaySseEventType.ToolOutput,
                Payload = new Dictionary<string, object?>
                {
                    ["type"] = GatewaySseEventType.ToolOutput, ["tool"] = Tool,
                    ["commandTaskId"] = _batch, ["stdout"] = _ids.ToJsonString()
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsCanonicalId(string? id) => id is { Length: 26 } && id[0] is >= '0' and <= '7' &&
        Ulid.TryParse(id, null, out var parsed) && parsed.ToString() == id;

    // The producer emits a growing full snapshot. Check its reserved identity and its bounded data
    // before treating an output from a historical envelope as a trusted card association.
    internal static int CountIds(string? tool, string? key, string? stdout)
    {
        if (tool != Tool || key is not { Length: 37 } || !key.StartsWith("jobs:", StringComparison.Ordinal) ||
            !Guid.TryParseExact(key.AsSpan(5), "N", out var batch) || batch.ToString("N") != key[5..] ||
            stdout is not { Length: > 0 and <= 1024 }) return 0;
        try
        {
            using var json = JsonDocument.Parse(stdout);
            if (json.RootElement.ValueKind != JsonValueKind.Array || json.RootElement.GetArrayLength() is 0 or > Limit) return 0;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in json.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } id ||
                    !IsCanonicalId(id) || !ids.Add(id)) return 0;
            }
            return ids.Count;
        }
        catch (JsonException)
        {
            return 0;
        }
    }
}
