// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using CodexFlow.Core.Models;
using CodexFlow.Core.Runtime;
using CodexFlow.QueryRuntime.Protocol;
using Xunit;

namespace CodexFlow.Core.Tests.Runtime;

public sealed class ForgeToolResultContextTests
{
    [Fact]
    public async Task AnOlderReadOnlyCommandCanBeSummarizedWithoutAlteringTheReceiptOrOriginal()
    {
        var context = new ForgeToolResultContext();
        var original = "$ git log\n" + new string('a', 3_000);
        var build = "$ dotnet build\n" + new string('b', 3_000);
        RuntimeMessage[] messages =
        [
            .. ToolMessages("old", "exec_cmd", original),
            .. ToolMessages("build", "exec_cmd", build),
            .. ToolMessages("denied", "exec_cmd", "$ git status\n" + new string('c', 3_000), succeeded: false),
            .. ToolMessages("latest-1", "exec_cmd", "$ git diff\n" + new string('d', 3_000)),
            .. ToolMessages("latest-2", "ivilson_read", "new read")
        ];
        Assert.Same(messages, context.Project(messages, out _));
        var listed = await Invoke(context, "list");
        Assert.Contains("old", listed.Output, StringComparison.Ordinal);
        foreach (var unavailable in new[] { "build", "denied", "latest-1" })
            Assert.Equal(ToolResultStatus.Failed, (await Invoke(context, "summarize", unavailable, "summary")).Status);

        Assert.Equal(ToolResultStatus.Success, (await Invoke(context, "summarize", "old", "Found the relevant commit.")).Status);
        var projected = context.Project(messages, out var removed);
        Assert.True(removed > 2_500);
        Assert.Equal(original, Result(messages[1]).Text);
        Assert.Equal(original, Result(messages[1]).Details!.StandardOutput);
        Assert.Null(Result(projected[1]).Details!.StandardOutput);
        Assert.Contains("Found the relevant commit", Result(projected[1]).Text, StringComparison.Ordinal);
        Assert.Equal(Result(messages[1]).InvocationId, Result(projected[1]).InvocationId);
        Assert.Equal(build, Result(projected[3]).Text);
        Assert.Contains(original, (await Invoke(context, "read", "old")).Output, StringComparison.Ordinal);
        Assert.Equal(ToolResultStatus.Failed, (await Invoke(new ForgeToolResultContext(), "read", "old")).Status);
    }

    [Fact]
    public async Task RepeatedHashlineReadsAreEligibleOnlyWhenTheFingerprintAndWindowMatch()
    {
        var context = new ForgeToolResultContext();
        string Read(string snapshot, string fingerprint) => JsonSerializer.Serialize(new
        {
            __icodex_tool_result = true,
            output = $"--- File (Hashline): src/a.cs ---\nSnapshotId: {snapshot}\nFingerprint: {fingerprint}\nWindow: 1-40\n" + new string('x', 700)
        });
        RuntimeMessage[] messages =
        [
            .. ToolMessages("older-snapshot", "hs_read", Read("snap-1", "same")),
            .. ToolMessages("different-file-version", "hs_read", Read("snap-2", "different")),
            .. ToolMessages("newest-snapshot", "hs_read", Read("snap-3", "same")),
            .. ToolMessages("next", "search_in_files", "results")
        ];
        context.Project(messages, out _);

        var listed = await Invoke(context, "list");
        Assert.Contains("older-snapshot", listed.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("different-file-version", listed.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("newest-snapshot", listed.Output, StringComparison.Ordinal);
        Assert.Equal(ToolResultStatus.Success, (await Invoke(context, "summarize", "older-snapshot", "Repeated the same window.")).Status);
        Assert.Contains("snap-1", (await Invoke(context, "read", "older-snapshot")).Output, StringComparison.Ordinal);
    }

    private static async Task<CodexToolResult> Invoke(ForgeToolResultContext tool, string action, string? id = null, string? summary = null)
        => await tool.ExecuteAsync(new Dictionary<string, object?> { ["action"] = action, ["reference"] = id, ["summary"] = summary },
            TestContext.Current.CancellationToken);

    private static RuntimeMessage[] ToolMessages(string id, string name, string text, bool succeeded = true)
    {
        var callId = new RuntimeInvocationId(id);
        var call = new RuntimeToolCall(callId, name, JsonSerializer.SerializeToElement(new { path = "src/a.cs" }));
        var result = new RuntimeToolResult(callId, text, succeeded, Details:
            new RuntimeToolResultDetails(succeeded ? RuntimeToolOutcome.Succeeded : RuntimeToolOutcome.Denied, StandardOutput: text));
        return
        [
            new(RuntimeMessageRole.Assistant, [new RuntimeToolCallItem(call)]),
            new(RuntimeMessageRole.Tool, [new RuntimeToolResultItem(result)])
        ];
    }

    private static RuntimeToolResult Result(RuntimeMessage message) => Assert.IsType<RuntimeToolResultItem>(Assert.Single(message.Items)).Result;
}
