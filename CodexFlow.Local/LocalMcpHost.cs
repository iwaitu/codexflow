// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodexFlow.Contracts.BusinessSkills;
using CodexFlow.Core.BusinessSkills;
using Microsoft.AspNetCore.DataProtection;

namespace CodexFlow.Local;

public sealed class LocalMcpHost(string credentialDirectory, CancellationToken stopping) : ILocalMcpHost
{
    private readonly Lazy<IDataProtectionProvider> _provider = new(() =>
    {
        var keys = Directory.CreateDirectory(Path.Combine(credentialDirectory, "mcp-keys"));
        LocalHostCredentials.ApplyCurrentUserDirectoryPermissions(keys.FullName);
        return DataProtectionProvider.Create(keys, builder =>
        {
            builder.SetApplicationName("CodexFlow.Local.Mcp");
            if (OperatingSystem.IsWindows())
            {
                builder.ProtectKeysWithDpapi();
            }
        });
    });

    public CancellationToken Stopping => stopping;

    public string Protect(string pluginId, McpStdioLaunch launch)
        => Protector(pluginId).Protect(JsonSerializer.Serialize(launch, LaunchJson.Default.McpStdioLaunch));

    public McpStdioLaunch Unprotect(string pluginId, string payload)
        => JsonSerializer.Deserialize(Protector(pluginId).Unprotect(payload), LaunchJson.Default.McpStdioLaunch)
            ?? throw new CryptographicException("Invalid local MCP configuration.");

    private IDataProtector Protector(string pluginId)
        => _provider.Value.CreateProtector("stdio.v1", pluginId);
}

[JsonSerializable(typeof(McpStdioLaunch))]
internal sealed partial class LaunchJson : JsonSerializerContext;
