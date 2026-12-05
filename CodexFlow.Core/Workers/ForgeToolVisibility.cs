// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.RegularExpressions;
using CodexFlow.Core.Abstractions;
using CodexFlow.Core.Agents.Tools;
using CodexFlow.Core.Runtime;
using Microsoft.Extensions.Logging;

namespace CodexFlow.Core.Workers;

/// <summary>The model-visible tools for one Forge attempt, selected from its frozen, authorized catalog.</summary>
internal sealed class ForgeToolVisibility
{
    private static readonly string[] InitialToolNames =
    [
        "search_file_index", "search_in_files", "glob", "ivilson_read", "hs_read", "ivilson_ls",
        "exec_cmd", "run_tests", "report_task_status", "forge_context"
    ];

    private readonly object _gate = new();
    private readonly IToolRegistry _registry;
    private readonly Func<IReadOnlyList<ICodexTool>> _getAuthorizedTools;
    private readonly HashSet<string> _frozenNames;
    private readonly HashSet<string> _visibleNames;
    private readonly ICodexTool _search;

    public ForgeToolVisibility(IToolRegistry registry, Func<IReadOnlyList<ICodexTool>> getAuthorizedTools,
        RequiredToolExecutionContract? requiredContract, ILogger<ToolSearchMetaTool> logger)
    {
        _registry = registry;
        _getAuthorizedTools = getAuthorizedTools;
        var tools = getAuthorizedTools().Where(tool => !string.Equals(tool.Name, "tool_search", StringComparison.OrdinalIgnoreCase)).ToArray();
        _frozenNames = tools.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _visibleNames = new HashSet<string>(InitialToolNames, StringComparer.OrdinalIgnoreCase);
        if (requiredContract is not null)
        {
            _visibleNames.UnionWith(requiredContract.AnyOfToolNames);
            if (requiredContract.PreferredRecoveryToolName is { } preferred)
                _visibleNames.Add(preferred);
        }

        _search = new ToolSearchMetaTool(registry, logger, new ToolSearchScope(() => VisibleTools().Select(tool => tool.Name).ToArray())
        {
            Discover = Discover
        });
        Catalog = [.. tools, _search];
    }

    public IReadOnlyList<ICodexTool> Catalog { get; }

    public IReadOnlyList<ICodexTool> VisibleTools()
    {
        lock (_gate)
        {
            return [.. _getAuthorizedTools().Where(tool => _frozenNames.Contains(tool.Name) && _visibleNames.Contains(tool.Name)), _search];
        }
    }

    private ICodexTool[] Discover(string query)
    {
        lock (_gate)
        {
            var authorized = _getAuthorizedTools().Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Forge searches for names or keywords, with literal matching before the registry's keyword fallback.
            var matches = _registry.SearchTools(Regex.Escape(query[..Math.Min(query.Length, 128)]))
                .Where(tool => _frozenNames.Contains(tool.Name) && authorized.Contains(tool.Name))
                .OrderByDescending(tool => string.Equals(tool.Name, query, StringComparison.OrdinalIgnoreCase))
                .ThenBy(tool => _visibleNames.Contains(tool.Name))
                .Take(ToolSearchScope.DefaultMaxResults).ToArray();
            _visibleNames.UnionWith(matches.Select(tool => tool.Name));
            return matches;
        }
    }
}
