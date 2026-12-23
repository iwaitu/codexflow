// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using CodexFlow.Gateway.Http;
using System.Reflection;
using CodexFlow.Core.Configuration;
using CodexFlow.Core.Execution;
using CodexFlow.Core.Execution.Approval;
using CodexFlow.Core.Models;
using CodexFlow.Core.Services;
using CodexFlow.Orchestration.Hosting;
using Microsoft.Extensions.Options;

namespace CodexFlow.Controllers;

public sealed record ExecutionSettingsDto(
    string Backend,
    string PermissionMode,
    bool ControlPlaneAvailable,
    bool SelfApprovalProtection,
    string TokenDeliveryMode);

public sealed record UpdateExecutionSettingsRequest(
    string? Backend = null,
    string? PermissionMode = null);

public sealed record ModelSettingsDto(
    string? ApiUrl,
    string? ApiMode,
    string? Model,
    int? MaxTokensLength,
    float? Temperature,
    float? TopP,
    bool ApiKeySet,
    string? ApiKeyLast4,
    bool SupportsMultimodal = false,
    string? MultimodalProbeStatus = null,
    string? MultimodalProbeMessage = null,
    string AuthMode = "ApiKey",
    int? ContextWindowTokens = null);

public sealed record UpdateModelSettingsRequest(
    string? ApiUrl = null,
    string? ApiMode = null,
    string? Model = null,
    int? MaxTokensLength = null,
    float? Temperature = null,
    float? TopP = null,
    string? ApiKey = null,
    bool? SupportsMultimodal = null,
    string? AuthMode = null);

public sealed record ChatGptAccountRequest(string? AccountId = null);

public sealed record PermissionRuleListResponse(
    int Count,
    IReadOnlyList<PersistedPermissionRule> Rules);

public sealed record DeletePermissionRuleResponse(
    bool Removed,
    string RuleId);

public sealed record PreflightIssueDto(
    string Component,
    string Message);

public sealed record SystemStatusSummaryDto(
    string Version,
    string ExecutionBackend,
    string PermissionMode,
    bool ControlPlaneAvailable,
    bool SelfApprovalProtection,
    string TokenDeliveryMode,
    bool BackendAvailable = true,
    string? BackendAvailabilityReason = null,
    bool DockerAvailable = false,
    string? DockerAvailabilityReason = null,
    bool ModelConfigured = false,
    bool? ModelReachable = false,
    string ModelProbeStatus = "Unknown",
    string PreflightMode = "Fail",
    IReadOnlyList<PreflightIssueDto>? PreflightIssues = null);

public sealed record SettingsErrorDto(
    string Code,
    string Message);

/// <summary>
/// Execution backend, permission mode, model settings, persistent <c>allow_always</c> rules, and system status endpoints.
/// Relaxing <see cref="ExecutionPermissionMode"/>, modifying model endpoint/keys, or managing persistent rules requires the control plane.
/// </summary>

public sealed class ExecutionSettingsController(
    IOptionsMonitor<ExecutionOptions> executionOptions,
    ExecutionPermissionClamp permissionClamp,
    IExecutionPermissionStore permissionStore,
    IExecutionSettingsService? settingsService = null,
    IControlPlaneStateProvider? controlPlane = null,
    IModelSettingsService? modelSettingsService = null,
    IHostPreflightService? preflightService = null,
    IConfiguration? configuration = null,
    ContextCompressionTriggerOptions? contextCompressionTriggerOptions = null,
    IMultimodalCapabilityProbe? multimodalProbe = null,
    ChatGptConnectionService? chatGptConnection = null) : GatewayEndpointHandler
{
    public IResult GetChatGptConnection() => chatGptConnection is null
        ? StatusCode(503, new SettingsErrorDto("chatgpt_unavailable", "ChatGPT sign-in requires the local host."))
        : Ok(chatGptConnection.Status());

    public async Task<IResult> ChatGptAction(string action, ChatGptAccountRequest request, CancellationToken ct)
    {
        if (!ControlPlaneAuthConstants.IsControlPlanePrincipal(User, controlPlane)) return Forbid();
        if (chatGptConnection is null) return GetChatGptConnection();
        try
        {
            if (action == "login") return Ok(chatGptConnection.BeginLogin(request.AccountId));
            if (action == "cancel") chatGptConnection.CancelLogin();
            else if (action == "logout") await chatGptConnection.SignOutAsync(ct).ConfigureAwait(false);
            else if (action == "select") await chatGptConnection.SelectAccountAsync(
                request.AccountId ?? throw new ArgumentException("AccountId is required."), ct).ConfigureAwait(false);
            return Ok(chatGptConnection.Status());
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or HttpRequestException)
        {
            return BadRequest(new SettingsErrorDto("chatgpt_connection_failed", "ChatGPT 连接操作失败，请检查网络或重新登录。"));
        }
    }

    public async Task<IResult> GetModelCatalog(CancellationToken ct)
    {
        if (chatGptConnection is null) return GetChatGptConnection();
        try { return Ok(await chatGptConnection.ListModelsAsync(ct).ConfigureAwait(false)); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or HttpRequestException)
        { return StatusCode(502, new SettingsErrorDto("model_catalog_unavailable", "无法获取模型列表，请检查连接或重新登录。")); }
    }

    public IResult GetExecutionSettings()
    {
        var (backend, mode) = permissionClamp.ResolveEffective(executionOptions);
        return Ok(new ExecutionSettingsDto(
            backend.ToString(),
            mode.ToString(),
            controlPlane?.IsControlPlaneAvailable ?? true,
            controlPlane?.SelfApprovalProtection ?? true,
            controlPlane?.TokenDeliveryMode ?? "Unknown"));
    }

    public IResult UpdateExecutionSettings(UpdateExecutionSettingsRequest request)
    {
        if (request is null)
        {
            return BadRequest(new SettingsErrorDto("invalid_request", "Request body is required."));
        }

        if (settingsService is null)
        {
            return StatusCode(503, new SettingsErrorDto("settings_unavailable", "Execution settings persistence is not configured on this host."));
        }

        ExecutionBackend? nextBackend = null;
        if (!string.IsNullOrWhiteSpace(request.Backend))
        {
            if (!Enum.TryParse<ExecutionBackend>(request.Backend, ignoreCase: true, out var parsedBackend) || !Enum.IsDefined(parsedBackend))
            {
                return BadRequest(new SettingsErrorDto("invalid_backend", "Backend must be Docker or Local."));
            }

            nextBackend = parsedBackend;
        }

        ExecutionPermissionMode? nextMode = null;
        if (!string.IsNullOrWhiteSpace(request.PermissionMode))
        {
            if (!Enum.TryParse<ExecutionPermissionMode>(request.PermissionMode, ignoreCase: true, out var parsedMode) || !Enum.IsDefined(parsedMode))
            {
                return BadRequest(new SettingsErrorDto("invalid_permission_mode", "PermissionMode must be Ask, AutoInWorkspace, FullAuto, or Deny."));
            }

            nextMode = parsedMode;
        }

        var isControlPlaneCaller = ControlPlaneAuthConstants.IsControlPlanePrincipal(User, controlPlane);

        // B6-1 & B7-1: Atomically verify live state, enforce normal-plane tighten-only authorization, persist to disk,
        // and update in-memory clamp without ever reading OptionsMonitor inside `_gate`.
        var applied = permissionClamp.TryApplySettingsUpdateAtomically(
            executionOptions,
            nextBackend,
            nextMode,
            isControlPlaneCaller,
            out var effectiveBackend,
            out var effectiveMode,
            (b, m) => _ = settingsService.Update(new ExecutionSettingsUpdate(b, m)));

        if (!applied)
        {
            return Forbid();
        }

        return Ok(new ExecutionSettingsDto(
            effectiveBackend.ToString(),
            effectiveMode.ToString(),
            controlPlane?.IsControlPlaneAvailable ?? true,
            controlPlane?.SelfApprovalProtection ?? true,
            controlPlane?.TokenDeliveryMode ?? "Unknown"));
    }

    public IResult ListPermissions()
    {
        if (!ControlPlaneAuthConstants.IsControlPlanePrincipal(User, controlPlane))
        {
            return Forbid();
        }

        var rules = permissionStore.ListRules();
        return Ok(new PermissionRuleListResponse(rules.Count, rules));
    }

    public IResult DeletePermission(string ruleId)
    {
        if (!ControlPlaneAuthConstants.IsControlPlanePrincipal(User, controlPlane))
        {
            return Forbid();
        }

        var removed = permissionStore.RemoveRule(ruleId);
        if (!removed)
        {
            return NotFound(new SettingsErrorDto("rule_not_found", $"Permission rule '{ruleId}' was not found."));
        }

        return Ok(new DeletePermissionRuleResponse(true, ruleId));
    }

    public IResult GetModelSettings()
    {
        if (modelSettingsService is null)
        {
            return StatusCode(503, new SettingsErrorDto("settings_unavailable", "Model settings persistence is not configured on this host."));
        }

        return Ok(ToModelDto(modelSettingsService.Read()));
    }

    public async Task<IResult> UpdateModelSettings(
        UpdateModelSettingsRequest request,
        CancellationToken ct = default)
    {
        if (!ControlPlaneAuthConstants.IsControlPlanePrincipal(User, controlPlane))
        {
            return Forbid();
        }

        if (request is null)
        {
            return BadRequest(new SettingsErrorDto("invalid_request", "Request body is required."));
        }

        if (modelSettingsService is null)
        {
            return StatusCode(503, new SettingsErrorDto("settings_unavailable", "Model settings persistence is not configured on this host."));
        }

        try
        {
            var current = modelSettingsService.Read();
            var existingCreds = modelSettingsService.ReadProbeCredentials();
            var modelConfig = configuration?.GetSection(ModelSettingsService.SectionName);
            var authMode = request.AuthMode ?? current.AuthMode;
            var effectiveApiUrl = request.ApiUrl ?? existingCreds.EndpointTemplate ?? modelConfig?["ApiUrl"];
            var effectiveApiMode = request.ApiMode ?? existingCreds.ApiMode ?? modelConfig?["ApiMode"];
            var effectiveModel = request.Model ?? existingCreds.Model ?? modelConfig?["Model"];
            var effectiveApiKey = request.ApiKey ?? existingCreds.ApiKey ?? modelConfig?["ApiKey"];
            if (authMode == "ChatGPT")
            {
                if (chatGptConnection is null) return GetChatGptConnection();
                var choices = await chatGptConnection.ListChatGptModelsAsync(ct).ConfigureAwait(false);
                var selectedModel = request.Model ?? current.Model ?? modelConfig?["ChatGPTModel"];
                if (selectedModel is null || !choices.Any(m => m.Id == selectedModel))
                    return BadRequest(new SettingsErrorDto("model_unavailable", "该模型不在当前账号的可用列表中。"));
                await chatGptConnection.DetectModelWindowAsync(null, null, selectedModel, true, fetchCatalog: false, ct).ConfigureAwait(false);
            }
            else if (chatGptConnection is not null && !string.IsNullOrWhiteSpace(effectiveModel) &&
                (request.Model is not null || request.ApiUrl is not null || request.ApiKey is not null || request.AuthMode is not null))
            {
                await chatGptConnection.DetectModelWindowAsync(effectiveApiUrl, effectiveApiKey, effectiveModel, false, fetchCatalog: true, ct)
                    .ConfigureAwait(false);
            }
            var updated = modelSettingsService.Update(new ModelSettingsUpdate(
                EndpointTemplate: request.ApiUrl,
                ApiMode: request.ApiMode,
                Model: request.Model,
                MaxTokensLength: request.MaxTokensLength,
                Temperature: request.Temperature,
                TopP: request.TopP,
                ApiKey: request.ApiKey,
                SupportsMultimodal: request.SupportsMultimodal,
                AuthMode: request.AuthMode));

            if (configuration is IConfigurationRoot root) root.Reload();

            // 写盘后立刻同步内存中的上下文窗口上限，避免等待配置文件 FileSystemWatcher 重载期间读到旧阈值。
            if (contextCompressionTriggerOptions is not null && updated.MaxTokensLength is > 0)
            {
                contextCompressionTriggerOptions.ModelMaxContextTokens = updated.MaxTokensLength.Value;
            }
            if (updated.AuthMode == "ChatGPT") return Ok(ToModelDto(updated));

            if (multimodalProbe is not null
                && !string.IsNullOrWhiteSpace(effectiveApiUrl)
                && !string.IsNullOrWhiteSpace(effectiveModel)
                && !string.IsNullOrWhiteSpace(effectiveApiKey))
            {
                var probe = await multimodalProbe
                    .ProbeAsync(effectiveApiUrl, effectiveApiMode, effectiveModel, effectiveApiKey, ct)
                    .ConfigureAwait(false);

                if (probe.IsSupported)
                {
                    updated = modelSettingsService.Update(new ModelSettingsUpdate(
                        SupportsMultimodal: true,
                        MultimodalProbeStatus: probe.Status,
                        MultimodalProbeMessage: probe.Message));
                }
                else if (string.Equals(probe.Status, "Unsupported", StringComparison.OrdinalIgnoreCase))
                {
                    updated = modelSettingsService.Update(new ModelSettingsUpdate(
                        SupportsMultimodal: false,
                        MultimodalProbeStatus: probe.Status,
                        MultimodalProbeMessage: probe.Message));
                }
                else
                {
                    var preservedSupportsMultimodal = request.SupportsMultimodal ?? updated.SupportsMultimodal;
                    var message = preservedSupportsMultimodal
                        ? $"{probe.Message}（已保留你手动开启的多模态设置）"
                        : probe.Message;
                    updated = modelSettingsService.Update(new ModelSettingsUpdate(
                        SupportsMultimodal: preservedSupportsMultimodal,
                        MultimodalProbeStatus: probe.Status,
                        MultimodalProbeMessage: message));
                }
            }
            else if (multimodalProbe is not null)
            {
                var preservedSupportsMultimodal = request.SupportsMultimodal ?? updated.SupportsMultimodal;
                updated = modelSettingsService.Update(new ModelSettingsUpdate(
                    SupportsMultimodal: preservedSupportsMultimodal,
                    MultimodalProbeStatus: "NotProbed",
                    MultimodalProbeMessage: "模型地址、API Key 或模型名称不完整，未执行多模态测试。"));
            }

            return Ok(ToModelDto(updated));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new SettingsErrorDto("invalid_model_settings", ex.Message));
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            return BadRequest(new SettingsErrorDto("model_connection_failed", "模型连接不可用，请检查连接或重新登录 ChatGPT。"));
        }
    }

    public async Task<IResult> GetSystemStatus(
        bool refresh = false,
        CancellationToken ct = default)
    {
        var (backend, mode) = permissionClamp.ResolveEffective(executionOptions);
        var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0";

        if (preflightService is not null)
        {
            var preflight = await preflightService.GetStatusAsync(backend, refresh, ct).ConfigureAwait(false);
            return Ok(new SystemStatusSummaryDto(
                Version: version,
                ExecutionBackend: backend.ToString(),
                PermissionMode: mode.ToString(),
                ControlPlaneAvailable: controlPlane?.IsControlPlaneAvailable ?? true,
                SelfApprovalProtection: controlPlane?.SelfApprovalProtection ?? true,
                TokenDeliveryMode: controlPlane?.TokenDeliveryMode ?? "Unknown",
                BackendAvailable: preflight.ActiveBackendAvailable,
                BackendAvailabilityReason: preflight.ActiveBackendReason,
                DockerAvailable: preflight.DockerAvailable,
                DockerAvailabilityReason: preflight.DockerReason,
                ModelConfigured: preflight.ModelConfigured,
                ModelReachable: preflight.ModelReachable,
                ModelProbeStatus: preflight.ModelProbeStatus,
                PreflightMode: preflight.PreflightMode.ToString(),
                PreflightIssues: preflight.Issues.Select(i => new PreflightIssueDto(i.Component, i.Message)).ToArray()));
        }

        var modelSection = configuration?.GetSection("VllmAgent");
        var modelConfigured = modelSettingsService?.Read() is { EndpointTemplate.Length: > 0, Model.Length: > 0, ApiKeySet: true }
            || (modelSection is not null &&
                !string.IsNullOrWhiteSpace(modelSection["ApiUrl"]) &&
                !string.IsNullOrWhiteSpace(modelSection["ApiKey"]) &&
                !string.IsNullOrWhiteSpace(modelSection["Model"]));
        if (modelSettingsService?.Read().AuthMode == "ChatGPT" || modelSection?["AuthMode"] == "ChatGPT")
        {
            var status = chatGptConnection?.Status();
            modelConfigured = status?.Accounts.Any(a => a.Id == status.ActiveAccountId && a.Connected && a.PlanEnabled) == true;
        }
        var preflightMode = configuration is not null
            ? HostPreflight.ResolvePreflightMode(configuration).ToString()
            : LocalPreflightMode.Fail.ToString();

        return Ok(new SystemStatusSummaryDto(
            Version: version,
            ExecutionBackend: backend.ToString(),
            PermissionMode: mode.ToString(),
            ControlPlaneAvailable: controlPlane?.IsControlPlaneAvailable ?? true,
            SelfApprovalProtection: controlPlane?.SelfApprovalProtection ?? true,
            TokenDeliveryMode: controlPlane?.TokenDeliveryMode ?? "Unknown",
            BackendAvailable: backend == CodexFlow.Core.Execution.ExecutionBackend.Local,
            BackendAvailabilityReason: null,
            DockerAvailable: false,
            DockerAvailabilityReason: null,
            ModelConfigured: modelConfigured,
            ModelReachable: modelConfigured ? null : false,
            ModelProbeStatus: modelConfigured ? "NotProbed" : "NotConfigured",
            PreflightMode: preflightMode,
            PreflightIssues: []));
    }

    private ModelSettingsDto ToModelDto(ModelSettingsView view)
        => new(
            view.EndpointTemplate,
            view.ApiMode,
            view.Model,
            view.MaxTokensLength,
            view.Temperature,
            view.TopP,
            view.ApiKeySet,
            view.ApiKeyLast4,
            view.SupportsMultimodal,
            view.MultimodalProbeStatus,
            view.MultimodalProbeMessage,
            view.AuthMode,
            chatGptConnection?.GetContextWindow(view.EndpointTemplate ?? configuration?["VllmAgent:ApiUrl"],
                view.Model ?? configuration?[view.AuthMode == "ChatGPT" ? "VllmAgent:ChatGPTModel" : "VllmAgent:Model"],
                view.AuthMode == "ChatGPT"));
}
