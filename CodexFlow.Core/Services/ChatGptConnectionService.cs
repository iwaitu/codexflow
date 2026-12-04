// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodexFlow.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using Newtonsoft.Json.Linq;

namespace CodexFlow.Core.Services;

public sealed record ChatGptAccountView(string Id, string Label, bool Connected, bool PlanEnabled);
public sealed record ChatGptConnectionView(string? ActiveAccountId, bool SigningIn, string? Error,
    IReadOnlyList<ChatGptAccountView> Accounts);
public sealed record ChatGptLoginView(string AuthorizationUrl);
public sealed record ModelChoice(string Id, string Label, int? ContextWindowTokens = null);

/// <summary>Local public OAuth client. Tokens never leave the backend or enter model settings.</summary>
public sealed class ChatGptConnectionService : IDisposable
{
    public const string Resource = "https://api.openai.com/v1";
    private const string Issuer = "https://auth.openai.com";
    private const string DirectScope = "chatgpt.tokens.use.direct";
    private static readonly string[] CredentialKeys = ["access_token", "refresh_token", "id_token", "scopes", "expires_at"];
    private static readonly string[] ContextWindowFields = ["context_window_tokens", "context_window", "max_model_len",
        "context_length", "max_context_length", "max_context_tokens"];
    private static readonly Regex OpenAiModelId = new(@"^gpt-[a-z0-9][a-z0-9.-]{0,95}$|^o[1-9][a-z0-9-]{0,95}$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex OpenAiContextLine = new(@"^- ([0-9][0-9,]*) context window\s*$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly string _path;
    private readonly IModelSettingsService _settings;
    private readonly IConfiguration _configuration;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<(Uri Catalog, bool ChatGpt, string Model), int> _detectedWindows = new();
    private CancellationTokenSource? _login;
    private Task? _loginTask;
    private string? _error;

    public ChatGptConnectionService(string credentialPath, IModelSettingsService settings,
        IConfiguration configuration, HttpClient? http = null)
    {
        _path = credentialPath;
        _settings = settings;
        _configuration = configuration;
        _http = http ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(45) };
    }

    private JObject Read() => GlobalSettingsFileStore.ReadLocked(_path, root => root);
    private T Write<T>(Func<JObject, T> action) => GlobalSettingsFileStore.UpdateAtomically(_path,
        root => (true, action(root)));
    private static JObject? Account(JObject root, string? id = null)
        => root["accounts"]?[id ?? root["active"]?.ToString() ?? ""] as JObject;
    private static bool HasPermission(JObject? account)
        => account?["scopes"] is JArray scopes && scopes.Values<string>().Contains(DirectScope);

    public ChatGptConnectionView Status()
    {
        var root = Read();
        var accounts = (root["accounts"] as JObject)?.Properties().Select(p =>
            new ChatGptAccountView(p.Name, p.Value["email"]?.ToString() ?? p.Name,
                !string.IsNullOrEmpty(p.Value["access_token"]?.ToString()), HasPermission(p.Value as JObject))).ToArray()
            ?? [];
        return new(root["active"]?.ToString(), _login is not null, _error, accounts);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2025", Justification = "The tracked login task owns and disposes the listener and cancellation source in its finally block; Dispose cancels and joins that task.")]
    public ChatGptLoginView BeginLogin(string? accountId = null)
    {
        lock (_gate)
        {
            if (_login is not null) throw new InvalidOperationException("A ChatGPT sign-in is already in progress.");
            _error = null;
            var root = Read();
            var saved = accountId is null ? null : Account(root, accountId)?.DeepClone() as JObject;
            if (accountId is not null && saved is null) throw new ArgumentException("Unknown ChatGPT account.");
            var hostId = Write(r => (r["host_id"] ??= "urn:uuid:" + Guid.NewGuid()).ToString());
            int port;
            using (var reservation = new TcpListener(IPAddress.Loopback, 0))
            {
                reservation.Start();
                port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            }
            var redirectUri = $"http://127.0.0.1:{port}/auth/callback";
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            var state = RandomValue();
            var nonce = RandomValue();
            var verifier = RandomValue();
            var query = new Dictionary<string, string>
            {
                ["client_id"] = saved?["client_id"]?.ToString() ?? "dynamic_agent_client",
                ["ext_agent_host_id"] = hostId, ["response_type"] = "code", ["redirect_uri"] = redirectUri,
                ["scope"] = "openid profile email offline_access resource.invoke " + DirectScope,
                ["resource"] = Resource, ["state"] = state, ["nonce"] = nonce,
                ["code_challenge_method"] = "S256",
                ["code_challenge"] = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            };
            if (saved is null) query["agent_name_hint"] = "CodexFlow";
            else if (!string.IsNullOrEmpty(saved["id_token"]?.ToString())) query["id_token_hint"] = saved["id_token"]!.ToString();
            var pending = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            _login = pending;
            _loginTask = FinishLoginAsync(listener, pending, saved, state, nonce, verifier, redirectUri);
            return new(Issuer + "/api/accounts/authorize?" + string.Join("&", query.Select(p =>
                Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value))));
        }
    }

    public void CancelLogin() { lock (_gate) { _login?.Cancel(); } }

    private async Task FinishLoginAsync(HttpListener listener, CancellationTokenSource pending, JObject? saved,
        string state, string nonce, string verifier, string redirectUri)
    {
        try
        {
            using var registration = pending.Token.Register(listener.Close);
            HttpListenerContext callback;
            while (true)
            {
                callback = await listener.GetContextAsync().WaitAsync(pending.Token).ConfigureAwait(false);
                if (callback.Request.Url?.AbsolutePath == "/auth/callback" &&
                    callback.Request.QueryString["state"] == state) break;
                callback.Response.StatusCode = 400;
                callback.Response.Close();
            }
            var query = callback.Request.QueryString;
            // No callback values, codes or tokens are reflected into the browser response.
            var page = Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><title>CodexFlow</title>Return to CodexFlow to view the sign-in result.");
            callback.Response.ContentType = "text/html; charset=utf-8";
            callback.Response.Headers["Cache-Control"] = "no-store";
            await callback.Response.OutputStream.WriteAsync(page, pending.Token).ConfigureAwait(false);
            callback.Response.Close();
            if (query["error"] is not null) throw new InvalidOperationException("ChatGPT 登录已取消或未获得授权。");
            var clientId = query["client_id"] ?? saved?["client_id"]?.ToString();
            if (string.IsNullOrEmpty(clientId) || clientId == "dynamic_agent_client" ||
                (saved is not null && clientId != saved["client_id"]?.ToString()))
                throw new InvalidOperationException("ChatGPT 注册信息无效，请重新登录。");
            var code = query["code"];
            if (string.IsNullOrEmpty(code)) throw new InvalidOperationException("ChatGPT 未返回授权码。");
            // Retain issued registration even if the one-use code expires before exchange.
            Write(r => { var all = r["accounts"] as JObject ?? new JObject();
                all[clientId] ??= new JObject { ["client_id"] = clientId }; r["accounts"] = all; return true; });
            var tokens = await ExchangeAsync(new()
            {
                ["grant_type"] = "authorization_code", ["client_id"] = clientId,
                ["code"] = code, ["code_verifier"] = verifier, ["redirect_uri"] = redirectUri,
                ["resource"] = Resource
            }, pending.Token).ConfigureAwait(false);
            var identity = await ValidateIdentityAsync(tokens["id_token"]?.ToString(), clientId, nonce, pending.Token).ConfigureAwait(false);
            if (saved?["subject"] is not null && saved["subject"]!.ToString() != identity.Subject)
                throw new InvalidOperationException("登录账号与所选 ChatGPT 账号不一致。");
            tokens["client_id"] = clientId;
            tokens["subject"] = identity.Subject;
            tokens["email"] = identity.Claims.FirstOrDefault(c => c.Type == "email")?.Value;
            await _gate.WaitAsync(pending.Token).ConfigureAwait(false);
            try
            {
                pending.Token.ThrowIfCancellationRequested();
                Write(r => { r["accounts"]![clientId] = tokens; r["active"] = clientId; return true; });
                if (HasPermission(tokens))
                {
                    var models = await FetchModelsAsync(tokens["access_token"]!.ToString(), true, pending.Token).ConfigureAwait(false);
                    var model = PreferredModel(models);
                    await DetectModelWindowAsync(null, null, model, true, fetchCatalog: false, pending.Token).ConfigureAwait(false);
                    _settings.Update(new ModelSettingsUpdate(AuthMode: "ChatGPT", Model: model, SupportsMultimodal: true));
                    ReloadConfiguration();
                }
            }
            finally { _gate.Release(); }
        }
        catch (Exception)
        {
            if (ReferenceEquals(_login, pending)) _error = pending.IsCancellationRequested
                ? "ChatGPT 登录已取消或超时。" : "ChatGPT 登录未完成，请重试。";
        }
        finally
        {
            listener.Close();
            lock (_gate) { if (ReferenceEquals(_login, pending)) _login = null; }
            pending.Dispose();
        }
    }

    private async Task<JwtSecurityToken> ValidateIdentityAsync(string? token, string clientId, string nonce, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token)) throw new SecurityTokenException("Missing ID token.");
        var jwks = new JsonWebKeySet(await _http.GetStringAsync(new Uri(Issuer + "/.well-known/jwks.json"), ct).ConfigureAwait(false));
        var validator = new JwtSecurityTokenHandler { MapInboundClaims = false };
        validator.ValidateToken(token, new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true, IssuerSigningKeys = jwks.GetSigningKeys(),
            ValidateIssuer = true, ValidIssuer = Issuer, ValidateAudience = true, ValidAudience = clientId,
            ValidateLifetime = true, RequireExpirationTime = true, RequireSignedTokens = true,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256], ClockSkew = TimeSpan.FromSeconds(30)
        }, out var validated);
        var identity = (JwtSecurityToken)validated;
        if (string.IsNullOrEmpty(identity.Subject) || identity.Claims.FirstOrDefault(c => c.Type == "nonce")?.Value != nonce)
            throw new SecurityTokenException("Invalid ID token nonce or subject.");
        return identity;
    }

    private async Task<JObject> ExchangeAsync(Dictionary<string, string> fields, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(fields);
        using var response = await _http.PostAsync(new Uri(Issuer + "/api/accounts/oauth/token"), content, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("ChatGPT 授权已失效，请重新登录。");
        JObject tokens;
        try { tokens = JObject.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)); }
        catch (Newtonsoft.Json.JsonException) { throw new InvalidOperationException("ChatGPT 返回了无效的授权响应。"); }
        if (string.IsNullOrEmpty(tokens["access_token"]?.ToString()) || string.IsNullOrEmpty(tokens["refresh_token"]?.ToString()))
            throw new InvalidOperationException("ChatGPT 返回了不完整的凭据。");
        tokens["expires_at"] = DateTimeOffset.UtcNow.AddSeconds(tokens.Value<int?>("expires_in") ?? 3600).ToUnixTimeSeconds();
        tokens["scopes"] = new JArray((tokens["scope"]?.ToString() ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return tokens;
    }

    public Task<string> GetAccessTokenAsync(CancellationToken ct) => GetAccountAccessTokenAsync(null, ct);

    private async Task<string> GetAccountAccessTokenAsync(string? accountId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var sessionLock = await AcquireSessionLockAsync(ct).ConfigureAwait(false);
            var root = Read();
            var account = Account(root, accountId) ?? throw new InvalidOperationException("请先登录 ChatGPT。");
            if (!HasPermission(account)) throw new InvalidOperationException("请在设置中授权使用 ChatGPT 订阅额度。");
            if (string.IsNullOrEmpty(account["access_token"]?.ToString())) throw new InvalidOperationException("请重新登录 ChatGPT。");
            if (account.Value<long>("expires_at") <= DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds())
            {
                var renewed = await ExchangeAsync(new()
                {
                    ["grant_type"] = "refresh_token", ["client_id"] = account["client_id"]!.ToString(),
                    ["refresh_token"] = account["refresh_token"]!.ToString(), ["resource"] = Resource
                }, ct).ConfigureAwait(false);
                if (renewed["scope"] is null) renewed["scopes"] = account["scopes"]?.DeepClone();
                // Identity comes from the already verified registration, not unverified replacement claims.
                account.Merge(renewed, new Newtonsoft.Json.Linq.JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
                Write(r => { r["accounts"]![accountId ?? root["active"]!.ToString()] = account; return true; });
                if (!HasPermission(account)) throw new InvalidOperationException("ChatGPT 订阅授权已撤销，请重新授权。");
            }
            return account["access_token"]!.ToString();
        }
        finally { _gate.Release(); }
    }

    public async Task SelectAccountAsync(string id, CancellationToken ct)
    {
        var token = await GetAccountAccessTokenAsync(id, ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var account = Account(Read(), id);
            if (!HasPermission(account) || string.IsNullOrEmpty(account?["access_token"]?.ToString()))
                throw new InvalidOperationException("请先为该账号登录并授权 ChatGPT 订阅额度。");
            var models = await FetchModelsAsync(token, true, ct).ConfigureAwait(false);
            var model = PreferredModel(models);
            await DetectModelWindowAsync(null, null, model, true, fetchCatalog: false, ct).ConfigureAwait(false);
            Write(r => { r["active"] = id; return true; });
            _settings.Update(new ModelSettingsUpdate(AuthMode: "ChatGPT", Model: model, SupportsMultimodal: true));
            ReloadConfiguration();
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> SignOutAsync(CancellationToken ct)
    {
        CancelLogin();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var sessionLock = await AcquireSessionLockAsync(ct).ConfigureAwait(false);
            var root = Read();
            var account = Account(root);
            var revoked = true;
            if (!string.IsNullOrEmpty(account?["refresh_token"]?.ToString()))
            {
                try
                {
                    var metadata = JObject.Parse(await _http.GetStringAsync(new Uri(Issuer + "/.well-known/openid-configuration"), ct).ConfigureAwait(false));
                    var endpoint = metadata.Value<string>("revocation_endpoint")!;
                    if (new Uri(endpoint).GetLeftPart(UriPartial.Authority) != Issuer) throw new InvalidOperationException("Invalid revocation endpoint.");
                    using var content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["token"] = account!["refresh_token"]!.ToString(), ["token_type_hint"] = "refresh_token",
                        ["client_id"] = account["client_id"]!.ToString()
                    });
                    using var response = await _http.PostAsync(new Uri(endpoint), content, ct).ConfigureAwait(false);
                    revoked = response.IsSuccessStatusCode;
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or
                    Newtonsoft.Json.JsonException or ArgumentException) { revoked = false; }
            }
            Write(r => { var a = Account(r); if (a is not null)
                foreach (var key in CredentialKeys) a.Remove(key);
                return true; });
            // Keep ChatGPT selected so sign-out cannot silently start billing the saved API key.
            _error = revoked ? null : "已在本机退出，未确认远端撤销。可在 ChatGPT 设置中断开 CodexFlow。";
            return revoked;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<ModelChoice>> ListModelsAsync(CancellationToken ct)
    {
        var section = _configuration.GetSection(ModelSettingsService.SectionName);
        var chatGpt = section["AuthMode"] == "ChatGPT";
        var endpoint = section["ApiUrl"];
        var model = section[chatGpt ? "ChatGPTModel" : "Model"];
        var models = chatGpt
            ? await ListChatGptModelsAsync(ct).ConfigureAwait(false)
            : await FetchModelsAsync(section["ApiKey"] ?? "", false, ct, endpoint).ConfigureAwait(false);
        if (model is not null)
        {
            await DetectModelWindowAsync(endpoint, null, model, chatGpt, fetchCatalog: false, ct).ConfigureAwait(false);
        }
        return models.Select(choice => choice.ContextWindowTokens is null
            ? choice with { ContextWindowTokens = GetContextWindow(endpoint, choice.Id, chatGpt) }
            : choice).ToArray();
    }

    public async Task<IReadOnlyList<ModelChoice>> ListChatGptModelsAsync(CancellationToken ct)
        => await FetchModelsAsync(await GetAccessTokenAsync(ct).ConfigureAwait(false), true, ct).ConfigureAwait(false);

    private string PreferredModel(IReadOnlyList<ModelChoice> models)
    {
        var current = _configuration["VllmAgent:ChatGPTModel"];
        return models.FirstOrDefault(m => m.Id == current)?.Id
            ?? (models.Count > 0 ? models[0].Id : throw new InvalidOperationException("该账号没有可用模型。"));
    }

    private async Task<IReadOnlyList<ModelChoice>> FetchModelsAsync(string token, bool chatGpt, CancellationToken ct,
        string? endpoint = null)
    {
        var uri = CatalogUri(endpoint, chatGpt) ?? throw new InvalidOperationException("请先配置模型服务。");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        JObject body;
        try { body = JObject.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)); }
        catch (Newtonsoft.Json.JsonException) { throw new InvalidOperationException("模型服务没有返回有效的模型列表。"); }
        var entries = (body[chatGpt ? "models" : "data"] as JArray) ?? [];
        var models = entries.OfType<JObject>().Where(m => !chatGpt || m.Value<string>("visibility") == "list")
            .Select(m => new ModelChoice(m.Value<string>(chatGpt ? "slug" : "id") ?? "",
                m.Value<string>("display_name") ?? m.Value<string>(chatGpt ? "slug" : "id") ?? "", ParseContextWindow(m)))
            .Where(m => m.Id.Length > 0).ToArray();
        foreach (var model in models)
            if (model.ContextWindowTokens is int window) _detectedWindows[(uri, chatGpt, model.Id)] = window;
        return models;
    }

    public int? GetContextWindow(string? endpoint, string? model, bool chatGpt)
        => model is not null && CatalogUri(endpoint, chatGpt) is { } uri &&
            _detectedWindows.TryGetValue((uri, chatGpt, model), out var window) ? window : null;

    public int? GetActiveContextWindow()
    {
        var section = _configuration.GetSection(ModelSettingsService.SectionName);
        var chatGpt = string.Equals(section["AuthMode"], "ChatGPT", StringComparison.OrdinalIgnoreCase);
        return GetContextWindow(section["ApiUrl"], section[chatGpt ? "ChatGPTModel" : "Model"], chatGpt);
    }

    public async Task DetectModelWindowAsync(string? endpoint, string? apiKey, string model, bool chatGpt,
        bool fetchCatalog, CancellationToken ct)
    {
        if (CatalogUri(endpoint, chatGpt) is not { } uri) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        if (fetchCatalog && !chatGpt)
        {
            try { await FetchModelsAsync(apiKey ?? "", false, deadline.Token, endpoint).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException ||
                ex is OperationCanceledException && !ct.IsCancellationRequested) { }
        }
        if (GetContextWindow(endpoint, model, chatGpt) is not null ||
            (!chatGpt && uri.GetLeftPart(UriPartial.Authority) != "https://api.openai.com") || !OpenAiModelId.IsMatch(model)) return;

        // OpenAI's public model objects do not guarantee a context-window field. Fetch only the selected model's official spec.
        try
        {
            var doc = new Uri($"https://developers.openai.com/api/docs/models/{Uri.EscapeDataString(model)}.md");
            var markdown = await _http.GetStringAsync(doc, deadline.Token).ConfigureAwait(false);
            var match = OpenAiContextLine.Match(markdown);
            if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture, out var window) && window > 0)
                _detectedWindows.TryAdd((uri, chatGpt, model), window);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested) { }
    }

    private static int? ParseContextWindow(JObject model)
    {
        foreach (var key in ContextWindowFields)
        {
            var value = model[key];
            if (value?.Type is JTokenType.Integer or JTokenType.String &&
                int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var window) && window > 0)
                return window;
        }
        return null;
    }

    private static Uri? CatalogUri(string? endpoint, bool chatGpt)
    {
        if (chatGpt) return new Uri(Resource + "/models");
        if (string.IsNullOrWhiteSpace(endpoint)) return null;
        try
        {
            var uri = CodexFlowModelsUri(endpoint);
            return uri.Scheme is "http" or "https" ? uri : null;
        }
        catch (UriFormatException) { return null; }
    }

    private static Uri CodexFlowModelsUri(string? template)
    {
        if (string.IsNullOrWhiteSpace(template)) throw new InvalidOperationException("请先配置模型服务。");
        var value = template.Replace("{1}", "models", StringComparison.Ordinal).TrimEnd('/');
        if (value.EndsWith("/chat/completions", StringComparison.Ordinal)) value = value[..^17];
        else if (value.EndsWith("/responses", StringComparison.Ordinal)) value = value[..^10];
        if (!value.EndsWith("/models", StringComparison.Ordinal)) value += "/models";
        return new Uri(value);
    }

    private static string RandomValue() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
    private void ReloadConfiguration() { if (_configuration is IConfigurationRoot root) root.Reload(); }

    private async Task<FileStream> AcquireSessionLockAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(_path + ".session.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { await Task.Delay(50, ct).ConfigureAwait(false); }
        }
    }

    public void Dispose()
    {
        CancelLogin();
        _loginTask?.GetAwaiter().GetResult();
        _login?.Dispose();
        _http.Dispose();
        _gate.Dispose();
    }
}
