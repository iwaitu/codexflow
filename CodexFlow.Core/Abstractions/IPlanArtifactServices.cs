// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using CodexFlow.Core.Models;
using CodexFlow.Core.Planning.Artifacts;

namespace CodexFlow.Core.Abstractions;

public interface IPlanArtifactStore
{
    Task<PlanArtifact?> GetAsync(string planArtifactId, CancellationToken ct = default);
    Task<PlanArtifact?> GetCurrentAsync(string sessionId, CancellationToken ct = default);
    Task<IReadOnlyList<PlanArtifact>> ListBySessionAsync(string sessionId, CancellationToken ct = default);
    Task SaveAsync(PlanArtifact artifact, CancellationToken ct = default);
    Task<bool> TrySaveCurrentAsync(PlanArtifact artifact, DateTime expectedUpdatedAtUtc, CancellationToken ct = default)
        => Task.FromResult(false);
    Task SetCurrentAsync(string sessionId, string planArtifactId, CancellationToken ct = default);
}

public interface IPlanFileService
{
    string GetPlanFilePath(CodexSession session, string planArtifactId);
    Task WriteAsync(CodexSession session, PlanArtifact artifact, string markdown, CancellationToken ct = default);
    Task<string?> ReadAsync(CodexSession session, PlanArtifact artifact, CancellationToken ct = default);
}

public interface IPlanBlueprintGenerator
{
    Task<string> GenerateAsync(CodexSession session, string goal, string context, CancellationToken ct = default);
}

public interface IPlanApprovalService
{
    Task<PlanArtifact> RequestApprovalAsync(string planArtifactId, CancellationToken ct = default);
    Task<PlanArtifact> ApproveAsync(string planArtifactId, string userId, string? feedback = null, bool acceptExistingDependencyDebt = false, CancellationToken ct = default);
    Task<PlanArtifact> ApproveAsync(string planArtifactId, string userId, string? feedback, CancellationToken cancellationToken)
        => ApproveAsync(planArtifactId, userId, feedback, ct: cancellationToken);
    Task<PlanArtifact> ApproveWithDependencyRemediationAsync(
        string planArtifactId, string userId, string? feedback, bool acceptExistingDependencyDebt, CancellationToken ct)
        => throw new NotSupportedException("This host does not support dependency remediation approval.");
    Task<PlanArtifact> ApproveWriteScopeAsync(
        string planArtifactId, string userId, string? feedback, bool acceptExistingDependencyDebt,
        bool allowCompatibleDependencyRemediation, ApprovedWriteScopeConsent consent, CancellationToken ct)
        => throw new NotSupportedException("This host does not support structured task write approval.");
    Task<PlanArtifact> RejectAsync(string planArtifactId, string userId, string? feedback = null, CancellationToken ct = default);
}

public interface IPlanProjectionService
{
    Task<PlanProjectionResult> ProjectAsync(PlanArtifact artifact, CodexSession session, CancellationToken ct = default);
}

public interface IPlanDiffService
{
    Task<PlanDiffResult> DiffAsync(string? fromPlanArtifactId, string toPlanArtifactId, CancellationToken ct = default);
}
