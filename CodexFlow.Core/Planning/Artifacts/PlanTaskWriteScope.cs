// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using CodexFlow.Core.Execution;
using CodexFlow.Core.Models;

namespace CodexFlow.Core.Planning.Artifacts;

/// <summary>Canonical repository-relative permissions for tasks in an approved artifact.</summary>
public static class PlanTaskWriteScope
{
    internal const string PreviewInstruction =
        "待审批任务的 Outputs 只列主要交付物。每个 code 任务的 WriteScope 必须列出完整的仓库相对写入范围，包括已有的关联测试、夹具、类型定义和调用方。" +
        "以 / 结尾的路径授权修改该目录中的已有和新增文件，精确文件路径只授权该文件。共享测试目录优先列具体文件。" +
        "遵守用户的整体约束和每步 ForbiddenPaths，禁止根目录、绝对路径和通配符。相关写入重叠时声明前置依赖或指定一个任务负责。analysis 任务的 WriteScope 写 null。";

    internal static bool TryResolve(CodexTask task, out ExportScope scope)
    {
        scope = ExportScope.Empty with { ExplicitTaskScope = true };
        if (task.WriteScope is not { Count: > 0 } entries ||
            !TryNormalize(entries, out var allowed) ||
            !TryNormalize(task.ForbiddenPaths ?? [], out var excluded))
        {
            return false;
        }

        scope = ExportScope.From(
            allowed.Where(p => !p.EndsWith('/')),
            allowed.Where(p => p.EndsWith('/')),
            disallowedDirectories: excluded) with { ExplicitTaskScope = true };
        return true;
    }

    public static bool TryNormalize(IEnumerable<string> entries, out string[] normalized)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry is null)
            {
                normalized = [];
                return false;
            }

            var candidate = entry.Replace('\\', '/');
            if (!TryNormalizePath(candidate, out var path))
            {
                normalized = [];
                return false;
            }

            paths.Add(candidate.EndsWith('/') ? path + "/" : path);
        }

        normalized = paths.Order(StringComparer.Ordinal).ToArray();
        return true;
    }

    internal static bool TryNormalizePath(string path, out string normalized)
        => WorkspacePath.TryNormalizeStrict(path, out normalized, out _) &&
           (path == normalized || path == normalized + "/") &&
           !WorkspacePath.IsProtected(normalized);

    /// <summary>Checks existing components without following a differently cased alias on a case-insensitive host.</summary>
    internal static bool HasCanonicalDiskPath(string workspaceRoot, string path)
    {
        var parent = workspaceRoot;
        try
        {
            foreach (var component in path.Split('/'))
            {
                var candidate = Path.Combine(parent, component);
                var entry = new FileInfo(candidate);
                if (!File.Exists(candidate) && !Directory.Exists(candidate) && entry.LinkTarget is null)
                {
                    return true;
                }

                if (!Directory.EnumerateFileSystemEntries(parent).Any(child =>
                        Path.GetFileName(child).Equals(component, StringComparison.Ordinal)) ||
                    (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                parent = candidate;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool TryComputeDigest(IReadOnlyList<CodexTask> tasks, out string? digest)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        digest = null;
        if (tasks.Any(t => t is null))
        {
            return false;
        }

        if (tasks.All(t => t.WriteScope is null))
        {
            return true;
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var data = new StringBuilder("codexflow-approved-write-scope-v1\n");
        foreach (var task in tasks)
        {
            if (string.IsNullOrWhiteSpace(task.Id) || !ids.Add(task.Id) ||
                task.Dependencies.Any(string.IsNullOrWhiteSpace) ||
                (CodexTaskClassifier.IsAnalysisTask(task) ? task.WriteScope != null : !TryResolve(task, out _)) ||
                !TryNormalize(task.WriteScope ?? [], out var allowed) ||
                !TryNormalize(task.ForbiddenPaths ?? [], out var excluded))
            {
                return false;
            }

            Append(data, "id", task.Id);
            Append(data, "type", CodexTaskClassifier.NormalizeTaskType(task.TaskType, task.Title, task.Description));
            foreach (var dependency in task.Dependencies) Append(data, "after", dependency);
            foreach (var path in allowed) Append(data, "write", path);
            foreach (var path in excluded) Append(data, "exclude", path);
        }

        digest = PlanArtifactSupport.ComputeMarkdownHash(data.ToString());
        return true;
    }

    internal static bool MatchesApproval(PlanArtifact artifact)
        => TryComputeDigest(artifact.Tasks, out var digest) &&
           string.Equals(digest, artifact.Approval?.ApprovedWriteScopeHash, StringComparison.Ordinal);

    public static string[] FindOverlappingTasks(CodexTask task, IEnumerable<CodexTask> otherTasks)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(otherTasks);
        if (!TryNormalize(task.WriteScope ?? [], out var paths))
        {
            return [];
        }

        return otherTasks.Where(other => other.Id != task.Id &&
                TryNormalize(other.WriteScope ?? [], out var otherPaths) &&
                paths.Any(path => otherPaths.Any(otherPath =>
                    path.Equals(otherPath, StringComparison.OrdinalIgnoreCase) ||
                    (path.EndsWith('/') && otherPath.StartsWith(path, StringComparison.OrdinalIgnoreCase)) ||
                    (otherPath.EndsWith('/') && path.StartsWith(otherPath, StringComparison.OrdinalIgnoreCase)))))
            .Select(other => other.Id).ToArray();
    }

    private static void Append(StringBuilder data, string field, string value)
        => data.Append(field).Append(':').Append(value.Length).Append(':').Append(value).Append('\n');
}
