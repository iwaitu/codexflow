// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using CodexFlow.Application.Jobs;
using CodexFlow.Contracts;
using CodexFlow.Core.Abstractions;
using CodexFlow.Core.Agents;
using CodexFlow.Core.Execution;
using CodexFlow.Core.Services;
using CodexFlow.Domain.Jobs;
using CodexFlow.Orchestration.Persistence;

namespace CodexFlow.Services.Background;

internal static class ArtifactDependencyRepairExecutor
{
    internal static async Task<string> ExecuteAsync(IServiceProvider services, BackgroundJob job, CancellationToken ct)
    {
        var queue = services.GetRequiredService<ArtifactDependencyRemediationJobs>();
        var approved = await queue.ResolveForJobAsync(job, ArtifactDependencyRemediationJobs.RepairType, ct);
        if (approved is null)
            return Failed("ArtifactRepairAuthorizationChanged", "自动补修已停止，验收回执、计划授权或依赖范围已变化。");
        var configuration = services.GetRequiredService<IConfiguration>();
        var nodeImage = configuration["ArtifactVerification:NodeImage"];
        var image = string.IsNullOrWhiteSpace(nodeImage) ? configuration["ArtifactVerification:Image"] : nodeImage;
        if (string.IsNullOrWhiteSpace(image))
            return Failed("ArtifactRepairImageUnavailable", "自动补修已停止，缺少 npm 隔离镜像。");

        var git = services.GetRequiredService<IGitService>();
        // Never recreate an earlier attempt's directory. A lease switch must not affect an existing worktree.
        var worktree = await git.CreateShadowWorktreeAsync(approved.Repository, $"repair-{Guid.NewGuid():N}", approved.Manifest.HeadCommit);
        if (worktree is null || await git.GetHeadHashAsync(worktree) != approved.Manifest.HeadCommit ||
            await git.HasUncommittedChangesAsync(worktree) != false)
            return Failed("ArtifactRepairWorktreeUnavailable", "自动补修已停止，无法建立干净的隔离工作树。");

        var scope = new TaskFileScopeDescriptor();
        scope.AllowedFiles.Add(NpmArtifactRepair.LockfilePath);
        var exportScope = TrustedExecutionContextFactory.ToExportScope(scope);
        var context = new TrustedExecutionContext
        {
            UserId = approved.Manifest.UserId, SessionId = approved.Manifest.SessionId, JobId = job.JobId,
            TaskId = job.TaskId!, AttemptId = $"{job.JobId}:{job.Attempt}", WorkspaceRoot = worktree,
            BaseCommit = approved.Manifest.HeadCommit, Scope = exportScope,
            ScopeHash = TrustedExecutionContextFactory.ComputeScopeHash(exportScope),
            Deadline = DateTimeOffset.UtcNow.AddMinutes(5)
        };
        var files = new[] { NpmArtifactRepair.ManifestPath, NpmArtifactRepair.LockfilePath };
        var opened = await services.GetRequiredService<IIsolatedExecutionService>()
            .OpenSessionAsync(context, new(image, EvidenceGlobs: files), ct);
        if (!opened.Decision.IsAllowed || opened.Session is null)
            return Failed("ArtifactRepairIsolationUnavailable", "自动补修已停止，无法启动 Docker 隔离环境。");
        await using var isolated = opened.Session;
        if (isolated.Layout.Backend != ExecutionBackend.Docker)
            return Failed("ArtifactRepairIsolationUnavailable", "自动补修需要 Docker 隔离环境。");

        var target = approved.Target;
        var command = new IsolatedCommandRequest([
            "sh", "-c",
            "cp -r /npm-cache /tmp/npm-cache && npm update --offline --ignore-scripts --package-lock-only --package-lock=true --no-audit --no-fund --workspaces=false --registry=https://registry.npmjs.org --userconfig=/tmp/codexflow-npm-user.rc --globalconfig=/tmp/codexflow-npm-global.rc --cache=/tmp/npm-cache --lockfile-version=\"$2\" -- \"$1\"",
            "codexflow-artifact-repair", target.Package, target.LockfileVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)
        ], Timeout: TimeSpan.FromMinutes(3));
        if (!Verification.VerificationStageRunner.Succeeded(await isolated.RunAsync(command, ct)))
            return Failed("ArtifactRepairOfflineUpdateFailed", "自动补修已停止，离线缓存未能生成目标锁文件。");

        var evidence = await isolated.ReadEvidenceAsync(files, ct);
        var manifestText = ReadEvidence(evidence, NpmArtifactRepair.ManifestPath);
        var lockText = ReadEvidence(evidence, NpmArtifactRepair.LockfilePath);
        if (manifestText?.ReplaceLineEndings("\n") != approved.OriginalManifest.ReplaceLineEndings("\n") ||
            lockText is null || !target.AcceptsOutput(approved.OriginalLock, lockText))
            return Failed("ArtifactRepairOutputRejected", "自动补修已停止，npm 未精确更新目标补丁或改变了其他锁定内容。");
        if (await queue.ResolveForJobAsync(job, ArtifactDependencyRemediationJobs.RepairType, ct) is null)
            return Failed("ArtifactRepairAuthorizationChanged", "自动补修已停止，当前计划授权已变化。");

        var exported = await isolated.ExportScopedChangesAsync(ct);
        if (!exported.Decision.IsAllowed || exported.Rejected.Count != 0 ||
            exported.Applied is not [{ Path: NpmArtifactRepair.LockfilePath }] ||
            (await git.GetWorkingTreeChangedFilesAsync(worktree, approved.Manifest.HeadCommit))
                .Select(change => change.FilePath).ToArray() is not [NpmArtifactRepair.LockfilePath])
            return Failed("ArtifactRepairExportRejected", "自动补修已停止，隔离环境拒绝了锁文件导出。");

        ct.ThrowIfCancellationRequested();
        if (!await git.CommitAsync(worktree, "Apply authorized npm dependency patch"))
            return Failed("ArtifactRepairCommitFailed", "自动补修已停止，无法提交锁文件。");
        var head = await git.GetHeadHashAsync(worktree);
        if (head is null || !await new GitArtifactInspector().HasDirectParentAsync(worktree, head, approved.Manifest.HeadCommit, ct) ||
            await queue.ResolveForJobAsync(job, ArtifactDependencyRemediationJobs.RepairType, ct) is null)
            return Failed("ArtifactRepairAuthorizationChanged", "自动补修无法交付，补修基准或计划授权已变化。");
        var manifest = await ForgeArtifactManifestFactory.CreateAsync(services, job,
            approved.Manifest.UserId, approved.Manifest.SessionId, approved.Repository, worktree,
            approved.Manifest.HeadCommit, head, scope, git, ct);
        if (manifest is null || manifest.ChangedPaths is not [NpmArtifactRepair.LockfilePath])
            return Failed("ArtifactRepairManifestUnavailable", "自动补修无法交付，缺少可信产物清单。");
        return OrchestrationPayloadJson.Write(("success", true), ("summary", "兼容依赖补修已提交，等待自动复验。"),
            ("artifactManifest", manifest), ("commitHash", head), ("worktreePath", worktree), ("worktreeRetained", true));
    }

    internal static async Task<string> ReverifyAsync(IServiceProvider services, BackgroundJob job, CancellationToken ct)
    {
        var queue = services.GetRequiredService<ArtifactDependencyRemediationJobs>();
        var approved = await queue.ResolveForJobAsync(job, ArtifactDependencyRemediationJobs.ReverifyType, ct);
        if (approved is null)
            return Failed("ArtifactRepairAuthorizationChanged", "自动复验已停止，原计划授权或回执已变化。");
        var repairedJobId = ArtifactDependencyRemediationJobs.JobId(
            ArtifactDependencyRemediationJobs.RepairType, approved.Source.JobId, approved.Fingerprint);
        var receipt = await services.GetRequiredService<IForgeArtifactVerificationService>().VerifyAsync(
            approved.Manifest.UserId, new VerifyForgeArtifactRequest(approved.Manifest.SessionId, repairedJobId), ct);
        return ArtifactQualityGate.Passes(receipt, approved.Manifest.SessionId, repairedJobId)
            ? OrchestrationPayloadJson.Write(("success", true), ("summary", "补修产物已通过隔离复验。"))
            : Failed(receipt.FailureCode ?? "SecurityGateNotPassed", "补修产物复验未通过，请在主会话处理验收回执。");
    }

    private static string? ReadEvidence(IReadOnlyList<EvidenceFile> evidence, string path)
    {
        var matches = evidence.Where(file => file.RelativePath == path).ToArray();
        return matches is [var file] ? Encoding.UTF8.GetString(file.Content.Span) : null;
    }

    private static string Failed(string code, string summary) =>
        OrchestrationPayloadJson.Write(("success", false), ("summary", summary), ("message", summary), ("detailCode", code));
}
