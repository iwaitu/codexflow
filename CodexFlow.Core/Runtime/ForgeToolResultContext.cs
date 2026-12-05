// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using System.Text.Json;
using CodexFlow.Core.Abstractions;
using CodexFlow.Core.Execution;
using CodexFlow.Core.Models;
using CodexFlow.QueryRuntime.Protocol;

namespace CodexFlow.Core.Runtime;

/// <summary>Projects replaceable observations into the model view without altering runtime history or receipts.</summary>
internal sealed class ForgeToolResultContext : ICodexTool
{
    public const string ToolName = "forge_context";
    private const int MaxSavedResults = 24;
    private const int MaxSummaryChars = 400;
    private const int ReadPageChars = 4_096;
    private const int RecentResultsToKeep = 2;

    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.Ordinal)
        { "rg", "grep", "ls", "cat", "head", "tail", "wc", "tree" };
    private static readonly HashSet<string> ReadOnlyGitCommands = new(StringComparer.Ordinal)
        { "diff", "status", "show", "log", "ls-files" };

    private readonly object _gate = new();
    private Dictionary<string, Observation> _eligible = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SavedObservation> _saved = new(StringComparer.Ordinal);

    public string Name => ToolName;
    public string Description => "整理本次 Forge 运行的较早工具结果。用 list 查看可整理的长命令输出和重复读取，用 summarize 提交 reference 与简短事实摘要，用 read 按 reference 分段重读原文。保留所有验证回执和最近的结果。";
    public ToolCategory Category => ToolCategory.System;
    public ToolCapability Capability => ToolCapability.ReadOnly;
    public ToolExecutionMetadata Metadata => new(false, false, false, ToolInterruptBehavior.CancelSafe, 12_288);
    public IReadOnlyList<int> AllowedStages => [];

    public Task<CodexToolResult> ExecuteAsync(Dictionary<string, object?> arguments, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var reference = arguments.GetValueOrDefault("reference") as string;
            return Task.FromResult((arguments.GetValueOrDefault("action") as string) switch
            {
                "list" => List(),
                "summarize" => Summarize(reference, arguments.GetValueOrDefault("summary") as string),
                "read" => Read(reference, arguments.GetValueOrDefault("offset") is int offset ? offset : 0),
                _ => CodexToolResult.Error("请选择 list、summarize 或 read。")
            });
        }
    }

    internal IReadOnlyList<RuntimeMessage> Project(IReadOnlyList<RuntimeMessage> messages, out long removedChars)
    {
        lock (_gate)
        {
            removedChars = 0;
            var calls = new Dictionary<RuntimeInvocationId, RuntimeToolCall>();
            var results = new List<(int Message, int Item, RuntimeToolResult Result)>();
            for (var i = 0; i < messages.Count; i++)
            {
                var message = messages[i];
                for (var j = 0; j < message.Items.Count; j++)
                {
                    if (message.Role == RuntimeMessageRole.Assistant && message.Items[j] is RuntimeToolCallItem call && !call.Call.InformationalOnly)
                        calls[call.Call.InvocationId] = call.Call;
                    if (message.Role == RuntimeMessageRole.Tool && message.Items[j] is RuntimeToolResultItem result)
                        results.Add((i, j, result.Result));
                }
            }

            _eligible = new Dictionary<string, Observation>(StringComparer.Ordinal);
            var seenReads = new HashSet<(string Name, string Arguments, string Text)>();
            RuntimeMessage[]? projected = null;
            for (var index = results.Count - 1; index >= 0; index--)
            {
                var (messageIndex, itemIndex, result) = results[index];
                if (result is not { Success: true, Error: null, Text: { Length: > 0 } text } ||
                    result.Artifacts is { Count: > 0 } || result.Details is { Truncated: true } ||
                    !calls.TryGetValue(result.InvocationId, out var call))
                    continue;

                var repeatedRead = (call.Name is "hs_read" or "ivilson_read") &&
                    ComparableRead(text) is { } comparable &&
                    !seenReads.Add((call.Name, call.Arguments.GetRawText(), comparable));
                if (index >= results.Count - RecentResultsToKeep)
                    continue;

                var reference = result.InvocationId.Value;
                if (_saved.TryGetValue(reference, out var saved) && saved.Original.Text == text && saved.Original.Tool == call.Name)
                {
                    projected ??= messages.ToArray();
                    var message = projected[messageIndex];
                    var items = message.Items.ToArray();
                    items[itemIndex] = new RuntimeToolResultItem(result with
                    {
                        Text = saved.Replacement,
                        Details = result.Details is null ? null : result.Details with { StandardOutput = null }
                    });
                    projected[messageIndex] = message with { Items = items };
                    removedChars += text.Length - saved.Replacement.Length;
                }
                else if (call.Name == "exec_cmd" && text.Length >= 2_048 && IsReadOnlyCompletedCommand(reference, text))
                    _eligible[reference] = new Observation(call.Name, text, "长命令输出");
                else if (repeatedRead && text.Length >= 512)
                    _eligible[reference] = new Observation(call.Name, text, "重复读取");
            }

            return projected ?? messages;
        }
    }

    private static string? ComparableRead(string text)
    {
        if (!text.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal)) return null;
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (!root.TryGetProperty("__icodex_tool_result", out var marker) || marker.ValueKind != JsonValueKind.True ||
                !(root.TryGetProperty("output", out var output) || root.TryGetProperty("Output", out output)) ||
                output.ValueKind != JsonValueKind.String || output.GetString() is not { } content)
                return null;

            if (content.StartsWith("--- File:", StringComparison.Ordinal)) return content;
            if (!content.StartsWith("--- File (Hashline):", StringComparison.Ordinal)) return null;

            // Keep the fingerprint, window and rendered anchors in the comparison. Only the read's fresh ID varies.
            var headerEnd = content.IndexOf('\n');
            var snapshotEnd = content.IndexOf('\n', headerEnd + 1);
            return headerEnd >= 0 && snapshotEnd > headerEnd &&
                content.AsSpan(headerEnd + 1).StartsWith("SnapshotId: ", StringComparison.Ordinal)
                ? string.Concat(content.AsSpan(0, headerEnd), content.AsSpan(snapshotEnd)) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsReadOnlyCompletedCommand(string reference, string text)
    {
        var observation = new ToolExecutionResult("exec_cmd", reference, text, true);
        if (ToolCommandObservation.Read(observation) is not { Outcome: ToolCommandOutcome.Passed, Output: not null } command ||
            RuntimeVerificationReceipt.Read(observation, command) is not null ||
            command.CommandLine.AsSpan(1).IndexOfAny(";&|`$><\\".AsSpan()) >= 0)
            return false;

        var words = command.CommandLine[1..].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 0 && (ReadOnlyCommands.Contains(words[0]) ||
            words.Length >= 2 && words[0] == "git" && ReadOnlyGitCommands.Contains(words[1]));
    }

    private CodexToolResult List()
    {
        if (_eligible.Count == 0)
            return CodexToolResult.Succeeded("目前没有可整理的较早结果。");

        var rows = _eligible.Take(12).Select(entry => $"{entry.Key} · {entry.Value.Tool} · {entry.Value.Kind} · {entry.Value.Text.Length} 字符");
        return CodexToolResult.Succeeded(string.Join('\n', rows));
    }

    private CodexToolResult Summarize(string? reference, string? summary)
    {
        if (reference is null || !_eligible.TryGetValue(reference, out var original))
            return CodexToolResult.Error("该引用当前不可整理。请用 list 查看本次运行可用的引用。");
        if (_saved.Count >= MaxSavedResults || string.IsNullOrWhiteSpace(summary) || summary.Length > MaxSummaryChars)
            return CodexToolResult.Error($"请提供不超过 {MaxSummaryChars} 字符的摘要。每次运行最多整理 {MaxSavedResults} 条结果。");

        var replacement = $"[模型整理的工具结果，原文引用 {reference}]\n{summary.Trim()}\n使用 forge_context 的 read 重读原文。";
        if (replacement.Length >= original.Text.Length)
            return CodexToolResult.Error("摘要和引用需要比原文短。");

        _saved.Add(reference, new SavedObservation(original, replacement));
        _eligible.Remove(reference);
        return CodexToolResult.Succeeded($"已整理 {reference}。原文可在本次运行用 read 重读。");
    }

    private CodexToolResult Read(string? reference, int offset)
    {
        if (reference is null || !_saved.TryGetValue(reference, out var saved))
            return CodexToolResult.Error("本次运行没有该原文引用。请使用现有工具结果或重新读取来源。");
        var text = saved.Original.Text;
        if (offset < 0 || offset >= text.Length || char.IsLowSurrogate(text[offset]))
            return CodexToolResult.Error("读取位置不在原文字符边界内。");

        var end = Math.Min(text.Length, offset + ReadPageChars);
        if (end < text.Length && char.IsLowSurrogate(text[end])) end--;
        var header = new StringBuilder().Append("原文引用 ").Append(reference).Append("，字符 ")
            .Append(offset).Append('–').Append(end).Append(" / ").Append(text.Length);
        if (end < text.Length) header.Append("，下一段 offset=").Append(end);
        return CodexToolResult.Succeeded(header.AppendLine().Append(text.AsSpan(offset, end - offset)).ToString());
    }

    private sealed record Observation(string Tool, string Text, string Kind);
    private sealed record SavedObservation(Observation Original, string Replacement);
}
