using CodexFlow.Core.Configuration;
using CodexFlow.Core.Services;

namespace CodexFlow.Local;

internal sealed class ModelCatalogWarmup(ChatGptConnectionService catalog, IConfiguration configuration,
    ILogger<ModelCatalogWarmup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var section = configuration.GetSection(ModelSettingsService.SectionName);
        var chatGpt = section["AuthMode"] == "ChatGPT";
        if (string.IsNullOrWhiteSpace(section[chatGpt ? "ChatGPTModel" : "Model"])) return;

        try
        {
            await catalog.ListModelsAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or OperationCanceledException or
            Newtonsoft.Json.JsonException or IOException)
        {
            if (!stoppingToken.IsCancellationRequested)
                logger.LogDebug("The model catalog could not be loaded during startup.");
        }
    }
}
