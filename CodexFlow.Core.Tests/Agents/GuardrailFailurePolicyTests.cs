// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using CodexFlow.Core.Abstractions;
using CodexFlow.Core.Agents;
using CodexFlow.Core.Agents.Adapters;
using CodexFlow.Core.Runtime;
using CodexFlow.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace CodexFlow.Core.Tests.Agents;

public sealed class GuardrailFailurePolicyTests
{
    private static CodexSession Session() => new() { Id = "guard-policy", WorkspacePath = Path.GetTempPath() };
    private static Dictionary<string, object?> Arguments() => new() { ["path"] = "new.cs" };
    private static DefaultCodexGuardrail Guard(Mock<ICodeAnalysisService> analysis) =>
        new(analysis.Object, NullLogger<DefaultCodexGuardrail>.Instance);

    [Fact]
    public void UninitializedDecision_DoesNotAuthorizeWrite() => Assert.False(new GuardrailCheckResult().IsAllowed);

    [Fact]
    public async Task AdapterFailure_DoesNotTurnDenialIntoPermission()
    {
        var guard = new Mock<ICodexGuardrail>();
        guard.Setup(x => x.CheckAsync(It.IsAny<CodexSession>(), It.IsAny<string>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("unavailable"));
        var adapter = new KernelRuntimeEventAdapter(Session(), CodexAgentRole.Forge, null, guard.Object, NullLogger.Instance, null);
        var decision = await adapter.OnToolCallRequestedAsync("hs_write", Arguments(), Session());
        Assert.True(decision.ShouldBlock);
        Assert.Equal("AnalysisUnavailable", decision.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingGraphOrDecision_DeniesWrite(bool missingDecision)
    {
        var analysis = new Mock<ICodeAnalysisService>();
        analysis.Setup(x => x.BuildGraphAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(missingDecision ? new DependencyGraph() : null!);
        var result = await Guard(analysis).CheckAsync(Session(), "write_file", Arguments());
        Assert.False(result.IsAllowed);
        Assert.Equal("AnalysisUnavailable", result.ReasonCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnalysisFailure_DeniesWrite(bool timeout)
    {
        var analysis = new Mock<ICodeAnalysisService>();
        analysis.Setup(x => x.BuildGraphAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(timeout ? new TimeoutException() : new IOException("analysis failed"));
        var result = await Guard(analysis).CheckAsync(Session(), "write_file", Arguments());
        Assert.False(result.IsAllowed);
        Assert.Equal(timeout ? "AnalysisTimeout" : "AnalysisUnavailable", result.ReasonCode);
    }

    [Fact]
    public async Task SuccessfulEmptyGraph_StillUsesExplicitPolicyDecision()
    {
        var analysis = new Mock<ICodeAnalysisService>();
        analysis.Setup(x => x.BuildGraphAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DependencyGraph());
        analysis.Setup(x => x.CheckGuardrailAsync(It.IsAny<DependencyGraph>(), "new.cs", It.IsAny<string>()))
            .ReturnsAsync(new GuardrailResult(false, null));
        Assert.True((await Guard(analysis).CheckAsync(Session(), "write_file", Arguments())).IsAllowed);
        analysis.Verify(x => x.CheckGuardrailAsync(It.IsAny<DependencyGraph>(), "new.cs", It.IsAny<string>()), Times.Once);
    }

    [Theory]
    [InlineData("apply_patch", "patch")]
    [InlineData("apply_patch", "patch_content")]
    [InlineData("ivilson_smart_patch", "patch_content")]
    public async Task PatchGuardrailChecksEveryPatchTargetAndBlocksProtectedFiles(string tool, string argument)
    {
        var graph = new DependencyGraph();
        var analysis = new Mock<ICodeAnalysisService>();
        analysis.Setup(x => x.BuildGraphAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(graph);
        analysis.Setup(x => x.CheckGuardrailAsync(graph, "src/Allowed.cs", "Medium")).ReturnsAsync(new GuardrailResult(false, null));
        analysis.Setup(x => x.CheckGuardrailAsync(graph, "src/Protected.cs", "Medium")).ReturnsAsync(new GuardrailResult(true, "protected"));
        const string patch = """
            diff --git a/src/Allowed.cs b/src/Allowed.cs
            --- a/src/Allowed.cs
            +++ b/src/Allowed.cs
            @@ -1 +1 @@
            -old
            +new
            diff --git a/src/Protected.cs b/src/Protected.cs
            --- a/src/Protected.cs
            +++ b/src/Protected.cs
            @@ -1 +1 @@
            -old
            +new
            """;

        var result = await Guard(analysis).CheckAsync(Session(), tool,
            new Dictionary<string, object?> { [argument] = patch, ["path"] = "decoy.cs" });

        Assert.False(result.IsAllowed);
        Assert.Equal("protected", result.Reason);
        analysis.Verify(x => x.BuildGraphAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        analysis.Verify(x => x.CheckGuardrailAsync(graph, "src/Allowed.cs", "Medium"), Times.Once);
        analysis.Verify(x => x.CheckGuardrailAsync(graph, "src/Protected.cs", "Medium"), Times.Once);
        analysis.Verify(x => x.CheckGuardrailAsync(graph, "decoy.cs", "Medium"), Times.Never);
    }

    [Fact]
    public async Task PatchGuardrailDoesNotAcceptADecoyPathWithoutAPatchTarget()
    {
        var analysis = new Mock<ICodeAnalysisService>();
        var result = await Guard(analysis).CheckAsync(Session(), "apply_patch", Arguments());

        Assert.False(result.IsAllowed);
        Assert.Equal("UnknownTargetPath", result.ReasonCode);
        analysis.Verify(x => x.BuildGraphAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PatchGuardrailUsesTheHashlineRequestTarget()
    {
        var graph = new DependencyGraph();
        var analysis = new Mock<ICodeAnalysisService>();
        analysis.Setup(x => x.BuildGraphAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(graph);
        analysis.Setup(x => x.CheckGuardrailAsync(graph, "src/Real.cs", "Medium")).ReturnsAsync(new GuardrailResult(false, null));
        var arguments = new Dictionary<string, object?>
        {
            ["edit_mode"] = "hashline",
            ["request"] = new Dictionary<string, object?> { ["filePath"] = "src/Real.cs" },
            ["path"] = "decoy.cs"
        };

        var result = await Guard(analysis).CheckAsync(Session(), "apply_patch", arguments);

        Assert.True(result.IsAllowed, result.Reason);
        analysis.Verify(x => x.CheckGuardrailAsync(graph, "src/Real.cs", "Medium"), Times.Once);
        analysis.Verify(x => x.CheckGuardrailAsync(graph, "decoy.cs", "Medium"), Times.Never);
    }

    [Fact]
    public async Task CallerCancellation_Propagates()
    {
        using var cancellation = new CancellationTokenSource();
        var analysis = new Mock<ICodeAnalysisService>();
        analysis.Setup(x => x.BuildGraphAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() => { cancellation.Cancel(); return Task.FromCanceled<DependencyGraph>(cancellation.Token); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Guard(analysis).CheckAsync(Session(), "write_file", Arguments(), cancellation.Token).AsTask());
    }
}
