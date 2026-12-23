// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using CodexFlow.Contracts.BusinessSkills;
using ModelContextProtocol;
using ModelContextProtocol.Client;

namespace CodexFlow.Core.BusinessSkills;

public sealed partial class McpBusinessPluginAdapter
{
    // Each discovery or tool invocation owns its process, including initialization and shutdown.
    // Never forward the backend's environment, stderr or launch arguments to logs or API errors.
    private async Task<McpClient> ConnectStdioAsync(string pluginId, string payload, CancellationToken ct)
    {
        var launch = _localHost!.Unprotect(pluginId, payload);
        if (!launch.Trusted)
        {
            throw new CryptographicException("Untrusted MCP launch.");
        }

        var env = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        if (launch.Env is not null)
        {
            foreach (var (name, value) in launch.Env)
            {
                env[name] = value;
            }
        }

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "CodexFlow.Local.Mcp",
            Command = launch.Command,
            Arguments = launch.Args ?? [],
            WorkingDirectory = launch.Cwd ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            InheritEnvironmentVariables = false,
            EnvironmentVariables = env,
            ShutdownTimeout = TimeSpan.FromSeconds(2)
        });
        return await McpClient.CreateAsync(transport, ClientOptions(45), loggerFactory: null, ct).ConfigureAwait(false);
    }

    public async Task<McpDiscoveryResult> DiscoverStdioAsync(
        string pluginId, string snapshotId, string payload, CancellationToken ct = default)
    {
        var correlationId = Guid.NewGuid().ToString("N");
        McpDiscoveryResult Failure(string code, string message) =>
            new(false, null, null, [], new BusinessSkillErrorDto(code, message, [], false, correlationId));

        if (_localHost is null)
        {
            return Failure(BusinessSkillErrorCodes.UnsupportedProtocol, "stdio 仅在 Local 后端可用。");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _localHost.Stopping);
        timeout.CancelAfter(TimeSpan.FromSeconds(55));
        try
        {
            await using var client = await ConnectStdioAsync(pluginId, payload, timeout.Token).ConfigureAwait(false);
            return await ListCapabilitiesAsync(client, pluginId, snapshotId, correlationId, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsLaunchFailure(ex))
        {
            return Failure(ex is UnsupportedProtocolVersionException ? BusinessSkillErrorCodes.UnsupportedProtocol :
                BusinessSkillErrorCodes.ConnectionUnavailable, LaunchError(ex));
        }
    }

    private async Task<CapabilityExecutionResult> InvokeStdioAsync(
        CapabilityExecutionRequest request, string toolName, CancellationToken ct)
    {
        if (_localHost is null || request.SourceUrl != $"stdio://local/{request.PluginId}")
        {
            return new() { ErrorCode = BusinessSkillErrorCodes.UnsupportedProtocol, ErrorMessage = "无效的本机 stdio 连接。" };
        }

        if (request.RemainingRequestBudget <= 0)
        {
            return new() { ErrorCode = BusinessSkillErrorCodes.BudgetExceeded, ErrorMessage = "External request budget exhausted." };
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _localHost.Stopping);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(request.RequestTimeoutSeconds, 1, 300)));
        var dispatched = false;
        try
        {
            await using var client = await ConnectStdioAsync(request.PluginId, request.ProtectedStdio!, timeout.Token).ConfigureAwait(false);
            dispatched = true;
            return await CallConnectedAsync(client, request, toolName, 1, 0, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsLaunchFailure(ex))
        {
            var uncertain = dispatched && request.EffectiveRisk != CapabilityRiskLevel.Read;
            return new()
            {
                RequestsConsumed = 1,
                OutcomeUnknown = uncertain,
                ErrorCode = uncertain ? BusinessSkillErrorCodes.OutcomeUnknown : BusinessSkillErrorCodes.ConnectionUnavailable,
                ErrorMessage = LaunchError(ex)
            };
        }
    }

    private static bool IsLaunchFailure(Exception ex) => ex is McpException or UnsupportedProtocolVersionException or IOException or Win32Exception
        or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException
        or CryptographicException or OperationCanceledException or TimeoutException or NotSupportedException;

    private static string LaunchError(Exception ex) => ex.GetBaseException() switch
    {
        CryptographicException => "无法解密本地 MCP 配置，请重新保存连接。",
        Win32Exception or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException => "无法启动 MCP 服务，请检查程序路径、工作目录和执行权限。可尝试使用绝对路径。",
        TimeoutException or OperationCanceledException => "本机 MCP 请求已超时或取消。",
        UnsupportedProtocolVersionException => $"本机 MCP 服务不支持所需的协议版本 {BusinessSkillDefaults.LockedMcpProtocolVersion}。",
        _ => "本机 MCP 通信失败，请检查程序路径、启动参数、依赖及标准输出是否符合 MCP 协议。"
    };
}
