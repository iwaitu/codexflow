using System.Net;
using System.Net.Http.Json;
using CodexFlow.Controllers;
using CodexFlow.Core.Execution;
using CodexFlow.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CodexFlow.Core.Tests.Gateway;

public sealed class ChatGptGatewayTests
{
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
