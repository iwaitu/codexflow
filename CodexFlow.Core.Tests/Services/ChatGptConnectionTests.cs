// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using CodexFlow.Core.Configuration;
using CodexFlow.Core.Services;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.IdentityModel.Tokens;
using Newtonsoft.Json.Linq;
using Xunit;

namespace CodexFlow.Core.Tests.Services;

public sealed class ChatGptConnectionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "codexflow-chatgpt-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Login_VerifiesIdentity_UsesIssuedClient_ListsModels_AndPreservesApiKey()
    {
        using var fixture = Create();
        var first = fixture.Service.BeginLogin();
        var query = QueryHelpers.ParseQuery(new Uri(first.AuthorizationUrl).Query);
        Assert.Equal("dynamic_agent_client", query["client_id"]);
        Assert.Equal("CodexFlow", query["agent_name_hint"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Contains("chatgpt.tokens.use.direct", query["scope"].ToString());
        fixture.Server.Nonce = query["nonce"].ToString();
        using var browser = new HttpClient();
        // Invalid state must not consume the legitimate pending authorization.
        using var rejected = await browser.GetAsync(query["redirect_uri"] + "?state=wrong&code=attack&client_id=bad");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using var accepted = await browser.GetAsync(query["redirect_uri"] + "?state=" + query["state"] + "&code=code&client_id=oaiapp_test");
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        await WaitForLogin(fixture.Service);
        var status = fixture.Service.Status();
        Assert.Null(status.Error);
        var account = Assert.Single(status.Accounts);
        Assert.True(account.Connected);
        Assert.True(account.PlanEnabled);
        Assert.Equal("user@example.test", account.Label);
        Assert.Equal("oaiapp_test", status.ActiveAccountId);
        Assert.Equal("oaiapp_test", fixture.Server.ExchangeClientId);
        Assert.Equal("ChatGPT", fixture.Settings.Read().AuthMode);
        Assert.Equal("gpt-visible", fixture.Settings.Read().Model);
        Assert.Equal("saved-api-key", fixture.Settings.ReadProbeCredentials().ApiKey);
        Assert.Equal("api-model", fixture.Settings.ReadProbeCredentials().Model);
        Assert.DoesNotContain("access-secret", System.Text.Json.JsonSerializer.Serialize(status), StringComparison.Ordinal);
        var model = Assert.Single(await fixture.Service.ListModelsAsync(default));
        Assert.Equal("Visible model", model.Label);
        Assert.Equal(1_050_000, model.ContextWindowTokens);
        Assert.Equal(1_050_000, fixture.Service.GetContextWindow(null, model.Id, chatGpt: true));
        Assert.Null(fixture.Service.GetContextWindow("https://api.example.test/v1", model.Id, chatGpt: false));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(fixture.Path));

        var reconnect = fixture.Service.BeginLogin(account.Id);
        var reconnectQuery = QueryHelpers.ParseQuery(new Uri(reconnect.AuthorizationUrl).Query);
        Assert.Equal(account.Id, reconnectQuery["client_id"]);
        Assert.Equal(query["ext_agent_host_id"], reconnectQuery["ext_agent_host_id"]);
        Assert.False(reconnectQuery.ContainsKey("agent_name_hint"));
        fixture.Service.CancelLogin();
        await WaitForLogin(fixture.Service);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Login_RejectsBadNonce_AndDoesNotEnableInferenceWithoutConsent(bool badNonce, bool denyPlan)
    {
        using var fixture = Create();
        fixture.Server.GrantPlan = !denyPlan;
        var query = QueryHelpers.ParseQuery(new Uri(fixture.Service.BeginLogin().AuthorizationUrl).Query);
        fixture.Server.Nonce = badNonce ? "wrong-nonce" : query["nonce"].ToString();
        using var browser = new HttpClient();
        using var response = await browser.GetAsync(query["redirect_uri"] + "?state=" + query["state"] + "&code=code&client_id=oaiapp_test");
        await WaitForLogin(fixture.Service);
        Assert.Equal("ApiKey", fixture.Settings.Read().AuthMode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.GetAccessTokenAsync(default));
        Assert.False(fixture.Service.Status().Accounts.Any(a => a.PlanEnabled));
    }

    [Fact]
    public async Task PlanTransport_RequiresOnlyTheSelectedNamespacedTool()
    {
        using var fixture = Create();
        Seed(fixture);
        using var capture = new DelegateHandler(async (request, ct) =>
        {
            var body = JObject.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("required", body.Value<string>("tool_choice"));
            Assert.False(body.Value<bool>("parallel_tool_calls"));
            var toolNamespace = Assert.Single(Assert.IsType<JArray>(body["tools"]));
            Assert.Equal("codexflow", toolNamespace.Value<string>("name"));
            var selected = Assert.Single(Assert.IsType<JArray>(toolNamespace["tools"]));
            Assert.Equal("git_clone", selected.Value<string>("name"));
            return Sse("response.completed", new JObject { ["id"] = "resp_ok", ["status"] = "completed" });
        });
        using var client = new HttpClient(new ChatGptPlanHttpHandler(fixture.Service, capture));
        using var payload = new StringContent("""
            {"tools":[{"type":"function","name":"read"},{"type":"function","name":"git_clone"}],"tool_choice":{"type":"function","name":"git_clone"}}
            """, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(ChatGptConnectionService.Resource + "/responses", payload);
        Assert.True(response.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Refresh_IsSerialized_AndLogoutKeepsRegistrationWithoutFallingBackToApiKey()
    {
        using var fixture = Create();
        Seed(fixture, expired: true);
        var tokens = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => fixture.Service.GetAccessTokenAsync(default)));
        Assert.All(tokens, token => Assert.Equal("access-secret", token));
        Assert.Equal(1, fixture.Server.RefreshCount);
        Assert.Contains("rotated-refresh", File.ReadAllText(fixture.Path), StringComparison.Ordinal);
        Assert.True(await fixture.Service.SignOutAsync(default));
        Assert.True(fixture.Server.Revoked);
        Assert.Equal("ChatGPT", fixture.Settings.Read().AuthMode);
        Assert.False(Assert.Single(fixture.Service.Status().Accounts).Connected);
        var cache = File.ReadAllText(fixture.Path);
        Assert.Contains("oaiapp_test", cache, StringComparison.Ordinal);
        Assert.DoesNotContain("access-secret", cache, StringComparison.Ordinal);
        Assert.DoesNotContain("rotated-refresh", cache, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.GetAccessTokenAsync(default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanTransport_UsesOAuthAndStatelessSse_ForBufferedAndStreamingCalls(bool streaming)
    {
        using var fixture = Create();
        Seed(fixture);
        using var capture = new DelegateHandler(async (request, ct) =>
        {
            Assert.Equal("access-secret", request.Headers.Authorization?.Parameter);
            var body = JObject.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.True(body.Value<bool>("stream"));
            Assert.False(body.Value<bool>("store"));
            Assert.Null(body["temperature"]);
            Assert.Null(body["max_output_tokens"]);
            Assert.Null(body["previous_response_id"]);
            Assert.Equal("developer", body["input"]![0]!["role"]);
            Assert.Equal("namespace", body["tools"]![0]!["type"]);
            Assert.Equal("exec", body["tools"]![0]!["tools"]![0]!["name"]);
            return Sse("response.completed", new JObject { ["id"] = "resp_ok", ["object"] = "response", ["status"] = "completed", ["output"] = new JArray() });
        });
        using var client = new HttpClient(new ChatGptPlanHttpHandler(fixture.Service, capture));
        using var content = new StringContent(new JObject
        {
            ["model"] = "gpt-visible", ["stream"] = streaming, ["store"] = true,
            ["temperature"] = 1, ["max_output_tokens"] = 100, ["previous_response_id"] = "old",
            ["input"] = new JArray(new JObject { ["role"] = "system", ["content"] = "test" }),
            ["tools"] = new JArray(new JObject { ["type"] = "function", ["name"] = "exec" })
        }.ToString(), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(ChatGptConnectionService.Resource + "/responses", content);
        var output = await response.Content.ReadAsStringAsync();
        Assert.Contains("resp_ok", output, StringComparison.Ordinal);
        Assert.Equal(streaming ? "text/event-stream" : "application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain("saved-api-key", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "response.output_text.delta")]
    [InlineData(true, "response.output_text.delta")]
    [InlineData(false, "response.failed")]
    [InlineData(true, "response.failed")]
    public async Task PlanTransport_RejectsTruncatedAndFailedResponses(bool streaming, string type)
    {
        using var fixture = Create();
        Seed(fixture);
        using var client = new HttpClient(new ChatGptPlanHttpHandler(fixture.Service,
            new DelegateHandler((_, _) => Task.FromResult(Sse(type, new JObject
            { ["error"] = new JObject { ["code"] = "subscription_sharing_usage_limit_exceeded" } })))));
        using var content = new StringContent(new JObject { ["stream"] = streaming, ["input"] = new JArray() }.ToString());
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var response = await client.PostAsync(ChatGptConnectionService.Resource + "/responses", content);
            await response.Content.ReadAsStringAsync();
        });
    }

    [Fact]
    public async Task PlanTransport_RefusesToSendCredentialsToAnotherOrigin()
    {
        using var fixture = Create();
        Seed(fixture);
        using var client = new HttpClient(new ChatGptPlanHttpHandler(fixture.Service,
            new DelegateHandler((_, _) => throw new Xunit.Sdk.XunitException("Network must not be called."))));
        using var content = new StringContent("{}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PostAsync("https://example.test/responses", content));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingModelClient_CompletesThroughSubscriptionTransport(bool streaming)
    {
        using var fixture = Create();
        Seed(fixture);
        using var http = new HttpClient(new ChatGptPlanHttpHandler(fixture.Service, new DelegateHandler((request, _) =>
        {
            Assert.Equal(ChatGptConnectionService.Resource + "/responses", request.RequestUri!.AbsoluteUri);
            var completed = new JObject { ["id"] = "resp_test", ["status"] = "completed", ["object"] = "response",
                ["output"] = new JArray(new JObject { ["type"] = "message", ["id"] = "msg_test", ["role"] = "assistant",
                    ["status"] = "completed", ["content"] = new JArray(new JObject { ["type"] = "output_text", ["text"] = "OK", ["annotations"] = new JArray() }) }) };
            var response = Sse("response.completed", completed);
            response.Content = new StringContent("data: {\"type\":\"response.output_text.delta\",\"delta\":\"OK\"}\n\n" +
                "data: " + new JObject { ["type"] = "response.completed", ["response"] = completed }.ToString(Newtonsoft.Json.Formatting.None) + "\n\n", Encoding.UTF8, "text/event-stream");
            return Task.FromResult(response);
        })));
        using var model = VllmChatClientFactory.Create(new Uri(ChatGptConnectionService.Resource + "/responses"), "oauth-managed", "gpt-visible", "Responses", http);
        if (streaming)
        {
            var result = new StringBuilder();
            await foreach (var update in model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")])) result.Append(update.Text);
            Assert.Equal("OK", result.ToString());
        }
        else Assert.Equal("OK", (await model.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")])).Text);
    }

    private Fixture Create()
    {
        Directory.CreateDirectory(_root);
        var settingsPath = Path.Combine(_root, "settings.json");
        var settings = new ModelSettingsService(settingsPath);
        settings.Update(new ModelSettingsUpdate(EndpointTemplate: "https://api.example.test/v1", Model: "api-model", ApiKey: "saved-api-key"));
        var config = new ConfigurationBuilder().AddJsonFile(settingsPath, optional: false).Build();
        var server = new OAuthServer();
        var path = Path.Combine(_root, "chatgpt.json");
        return new(new ChatGptConnectionService(path, settings, config, new HttpClient(server)), server, settings, path, config);
    }

    private static void Seed(Fixture fixture, bool expired = false)
    {
        File.WriteAllText(fixture.Path, new JObject
        {
            ["host_id"] = "urn:uuid:" + Guid.NewGuid(), ["active"] = "oaiapp_test",
            ["accounts"] = new JObject { ["oaiapp_test"] = new JObject
            {
                ["client_id"] = "oaiapp_test", ["subject"] = "user-1", ["email"] = "user@example.test",
                ["access_token"] = "access-secret", ["refresh_token"] = "old-refresh",
                ["expires_at"] = DateTimeOffset.UtcNow.AddHours(expired ? -1 : 1).ToUnixTimeSeconds(),
                ["scopes"] = new JArray("chatgpt.tokens.use.direct")
            } }
        }.ToString());
        fixture.Settings.Update(new ModelSettingsUpdate(AuthMode: "ChatGPT", Model: "gpt-visible"));
        fixture.Config.Reload();
    }

    private static async Task WaitForLogin(ChatGptConnectionService service)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (service.Status().SigningIn) await Task.Delay(20, timeout.Token);
    }

    private static HttpResponseMessage Sse(string type, JObject response) => new(HttpStatusCode.OK)
    { Content = new StringContent("data: " + new JObject { ["type"] = type, ["response"] = response }.ToString(Newtonsoft.Json.Formatting.None) + "\n\n", Encoding.UTF8, "text/event-stream") };

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class OAuthServer : HttpMessageHandler
    {
        private readonly RSA _key = RSA.Create(2048);
        public string Nonce { get; set; } = "";
        public bool GrantPlan { get; set; } = true;
        public string? ExchangeClientId { get; private set; }
        public int RefreshCount { get; private set; }
        public bool Revoked { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            JObject body;
            if (path.EndsWith("jwks.json", StringComparison.Ordinal))
            {
                var key = _key.ExportParameters(false);
                body = new JObject { ["keys"] = new JArray(new JObject
                { ["kty"] = "RSA", ["kid"] = "test", ["use"] = "sig", ["alg"] = "RS256",
                    ["n"] = Base64UrlEncoder.Encode(key.Modulus!), ["e"] = Base64UrlEncoder.Encode(key.Exponent!) }) };
            }
            else if (path.EndsWith("/token", StringComparison.Ordinal))
            {
                var fields = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
                ExchangeClientId = fields["client_id"];
                if (fields["grant_type"] == "refresh_token") RefreshCount++;
                var identity = new JwtSecurityToken("https://auth.openai.com", "oaiapp_test",
                    [new Claim("sub", "user-1"), new Claim("email", "user@example.test"), new Claim("nonce", Nonce)],
                    expires: DateTime.UtcNow.AddHours(1), signingCredentials: new SigningCredentials(new RsaSecurityKey(_key) { KeyId = "test" }, SecurityAlgorithms.RsaSha256));
                body = new JObject { ["access_token"] = "access-secret", ["refresh_token"] = "rotated-refresh",
                    ["expires_in"] = 3600, ["id_token"] = new JwtSecurityTokenHandler().WriteToken(identity),
                    ["scope"] = GrantPlan ? "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct" : "openid email" };
            }
            else if (path.EndsWith("/models", StringComparison.Ordinal)) body = new JObject { ["models"] = new JArray(
                new JObject { ["slug"] = "hidden", ["visibility"] = "hide" },
                new JObject { ["slug"] = "gpt-visible", ["display_name"] = "Visible model", ["visibility"] = "list" }) };
            else if (path.EndsWith("/gpt-visible.md", StringComparison.Ordinal))
            {
                Assert.Equal("developers.openai.com", request.RequestUri.Host);
                Assert.Null(request.Headers.Authorization);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("# Visible model\n\n- 1,050,000 context window\n- 128,000 max output tokens\n")
                };
            }
            else if (path.EndsWith("openid-configuration", StringComparison.Ordinal)) body = new JObject { ["revocation_endpoint"] = "https://auth.openai.com/revoke" };
            else if (path.EndsWith("/revoke", StringComparison.Ordinal)) { Revoked = true; body = new JObject(); }
            else throw new InvalidOperationException(path);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json") };
        }
        protected override void Dispose(bool disposing) { if (disposing) _key.Dispose(); base.Dispose(disposing); }
    }

    private sealed record Fixture(ChatGptConnectionService Service, OAuthServer Server, ModelSettingsService Settings, string Path, IConfigurationRoot Config) : IDisposable
    { public void Dispose() { Service.Dispose(); Server.Dispose(); (Config as IDisposable)?.Dispose(); } }
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
}
