// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using CodexFlow.Contracts.BusinessSkills;

namespace CodexFlow.Core.BusinessSkills;

/// <summary>Registered exclusively by the single-user Local host. No fallback on remote hosts.</summary>
public interface ILocalMcpHost
{
    string Protect(string pluginId, McpStdioLaunch launch);
    McpStdioLaunch Unprotect(string pluginId, string payload);
    CancellationToken Stopping { get; }
}
