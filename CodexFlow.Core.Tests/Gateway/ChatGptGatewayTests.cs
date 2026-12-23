using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CodexFlow.Controllers;
using CodexFlow.Core.Configuration;
using CodexFlow.Core.Execution;
using CodexFlow.Core.Models;
using CodexFlow.Core.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CodexFlow.Core.Tests.Gateway;

public sealed class ChatGptGatewayTests
{
    [Fact]
    public async Task ProviderContextWindow_UpdatesSettingsAndCompressionWhenModelChanges()
    {
        var root = Path.Combine(Path.GetTempPath(), "codexflow-model-context-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "settings.json");
        try
        {
            new ModelSettingsService(path).Update(new ModelSettingsUpdate(EndpointTemplate: "https://models.example.test/v1/{1}",
                Model: "wide", ApiKey: "test-key", MaxTokensLength: 128_000));
            await using var host = await P3TestHost.StartAsync(root, path, ExecutionBackend.Local, ExecutionPermissionMode.Ask,
                configureServices: (services, config) =>
                {
                    ((IConfigurationBuilder)config).AddJsonFile(path, optional: false, reloadOnChange: true);
                    services.AddSingleton(sp => new ChatGptConnectionService(Path.Combine(root, "auth.json"),
                        sp.GetRequiredService<IModelSettingsService>(), config, new HttpClient(new ModelCatalogHandler())));
                    services.AddSingleton(sp =>
                    {
                        var options = new ContextCompressionTriggerOptions { ModelMaxContextTokens = 128_000 };
                        options.UseDetectedModelWindow(sp.GetRequiredService<ChatGptConnectionService>().GetActiveContextWindow);
                        return options;
                    });
                    services.AddSingleton<IMultimodalCapabilityProbe>(Moq.Mock.Of<IMultimodalCapabilityProbe>(probe =>
                        probe.ProbeAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<string?>(), Moq.It.IsAny<string>(),
                            Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>()) ==
                        Task.FromResult(new MultimodalProbeResult(false, "Unsupported", "Test model"))));
                });
            using var normal = host.CreateNormalClient();
            using var control = host.CreateControlClient();
            using var bootstrap = await normal.PostAsJsonAsync("/api/gateway/session/bootstrap", new { });
            bootstrap.EnsureSuccessStatusCode();
            var session = (await bootstrap.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString();

            var catalog = await normal.GetFromJsonAsync<ModelChoice[]>("/api/settings/model/catalog");
            Assert.Equal(262_144, catalog!.Single(m => m.Id == "wide").ContextWindowTokens);
            Assert.Null(catalog!.Single(m => m.Id == "unknown").ContextWindowTokens);
            await AssertWindow(262_144);

            using var changed = await control.PutAsJsonAsync("/api/settings/model", new UpdateModelSettingsRequest(Model: "small"));
            changed.EnsureSuccessStatusCode();
            Assert.Equal(32_768, (await changed.Content.ReadFromJsonAsync<ModelSettingsDto>())!.ContextWindowTokens);
            await AssertWindow(32_768);

            using var unknown = await control.PutAsJsonAsync("/api/settings/model", new UpdateModelSettingsRequest(Model: "unknown"));
            unknown.EnsureSuccessStatusCode();
            Assert.Null((await unknown.Content.ReadFromJsonAsync<ModelSettingsDto>())!.ContextWindowTokens);
            await AssertWindow(128_000);

            async Task AssertWindow(int expected)
            {
                var usage = await normal.GetFromJsonAsync<JsonElement>($"/api/gateway/session/{session}/context-window");
                Assert.Equal(expected, usage.GetProperty("modelMaxTokens").GetInt32());
                Assert.Equal((int)Math.Ceiling(expected * 0.85), usage.GetProperty("compressionTriggerTokens").GetInt32());
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private sealed class ModelCatalogHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://models.example.test/v1/models", request.RequestUri?.AbsoluteUri);
            Assert.Equal("test-key", request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"data":[{"id":"wide","max_model_len":262144},{"id":"small","context_length":"32768"},
                      {"id":"unknown","context_length":-1,"max_output_tokens":16384}]}
                    """)
            });
        }
    }

    [Fact]
    public async Task ConnectionEndpoints_RequireControlPlane_AndSerializeLoginWithoutTokens()
    {
        var root = Path.Combine(Path.GetTempPath(), "codexflow-chatgpt-gateway-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var host = await P3TestHost.StartAsync(root, Path.Combine(root, "settings.json"),
                ExecutionBackend.Local, ExecutionPermissionMode.Ask, configureServices: (services, config) =>
                    services.AddSingleton(sp => new ChatGptConnectionService(Path.Combine(root, "auth.json"),
                        sp.GetRequiredService<CodexFlow.Core.Configuration.IModelSettingsService>(), config)));
            using var normal = host.CreateNormalClient();
            using var control = host.CreateControlClient();
            using var deniedStatus = await normal.GetAsync("/api/settings/chatgpt");
            Assert.Equal(HttpStatusCode.Forbidden, deniedStatus.StatusCode);
            foreach (var action in new[] { "login", "cancel", "select", "logout" })
            {
                using var denied = await normal.PostAsJsonAsync("/api/settings/chatgpt/" + action, new ChatGptAccountRequest());
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            }
            using var login = await control.PostAsJsonAsync("/api/settings/chatgpt/login", new ChatGptAccountRequest());
            login.EnsureSuccessStatusCode();
            var result = await login.Content.ReadFromJsonAsync<ChatGptLoginView>();
            Assert.StartsWith("https://auth.openai.com/api/accounts/authorize?", result!.AuthorizationUrl, StringComparison.Ordinal);
            using var cancel = await control.PostAsJsonAsync("/api/settings/chatgpt/cancel", new ChatGptAccountRequest());
            cancel.EnsureSuccessStatusCode();
            var status = await control.GetStringAsync("/api/settings/chatgpt");
            Assert.DoesNotContain("access_token", status, StringComparison.Ordinal);
            Assert.DoesNotContain("refresh_token", status, StringComparison.Ordinal);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}
