// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using CodexFlow.Gateway.Http;
using System.Security.Claims;
using CodexFlow.Application.Jobs;
using CodexFlow.Contracts;

namespace CodexFlow.Controllers;

/// <summary>Authenticated Gateway entry for verification of a stored Forge artifact.</summary>

public sealed class GatewayArtifactController(IForgeArtifactVerificationService verification) : GatewayEndpointHandler
{
    public async Task<IResult> CheckCandidate(CandidateCheckRequest request, CancellationToken ct)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
        if (string.IsNullOrWhiteSpace(request.JobId) || string.IsNullOrWhiteSpace(request.SessionId) ||
            !CodexFlow.Core.Execution.PinnedCommitSnapshotBuilder.IsFullCommitId(request.ExpectedCommit) || request.ExpectedAttempt < 0)
            return BadRequest("A session, job, attempt and full candidate commit are required.");
        var service = HttpContext.RequestServices.GetService<CodexFlow.Services.Background.CandidateCheckService>();
        if (service is null) return Results.StatusCode(503);
        var (status, receipt) = await service.RequestAsync(userId, request, ct);
        return status == 200 ? Ok(receipt!) : Results.StatusCode(status);
    }
    /// <summary>Verify a server-owned artifact; the caller cannot select a path or command.</summary>

    public async Task<IResult> Verify(VerifyForgeArtifactRequest request, CancellationToken ct)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
        if (string.IsNullOrWhiteSpace(request.SessionId) || string.IsNullOrWhiteSpace(request.JobId))
            return BadRequest("SessionId and JobId are required.");
        var receipt = await verification.VerifyAsync(userId, request, ct);
        return receipt.FailureCode == "ArtifactNotFound" ? NotFound() : Ok(receipt);
    }
}
