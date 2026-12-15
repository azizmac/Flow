using System.Text.Json;
using System.Text.Json.Serialization;
using Flow.Application.Abstractions;
using Flow.Infrastructure.Repositories;
using Flow.Shared.Contracts.Agents;
using AgentProfile = Flow.Domain.Entities.AgentProfile;
using DomainMode = Flow.Domain.Entities.AgentMode;

namespace Flow.Infrastructure.OpenCode;

/// <summary>Модели OpenCode v2 в том же рабочем каталоге, где Flow создаёт сессии.</summary>
internal sealed class OpenCodeModelCatalog(IHttpClientFactory clients, OpenCodeOptions options,
    RepositoryWorkspaceOptions workspace) : IAgentModelCatalog
{
    public async Task<AgentModelCatalogResponse> GetAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var defaults = new List<AgentModelOption>(2);
        if (options.LocalModel is { } local)
            defaults.Add(new(AgentMode.Local, local, []));
        if (options.SubscriptionModel is { } subscription)
            defaults.Add(new(AgentMode.Subscription, subscription, []));
        if (defaults.Count == 0) return new([], true);

        // Проверка при сохранении должна учесть отключённые модели и изменившиеся варианты.
        // Не храним копию каталога между запросами.
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 1, 5)));
            using var client = clients.CreateClient(OpenCodeClient.HttpClientName);
            client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
            var directory = Uri.EscapeDataString(workspace.AgentWorkspaceRoot);
            using var response = await client.GetAsync($"api/model?types=chat&location%5Bdirectory%5D={directory}", timeout.Token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var result = await JsonSerializer.DeserializeAsync<Catalog>(stream, JsonSerializerOptions.Web, timeout.Token);
            if (result?.Data is null) return new(defaults, true);

            var models = new List<AgentModelOption>();
            foreach (var profile in defaults)
            {
                var (provider, _) = options.Resolve(profile.Mode == AgentMode.Local ? DomainMode.Local : DomainMode.Subscription);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in result.Data)
                {
                    if (item is not { Enabled: true, Type: null or "chat", Status: "active" or "beta" or "alpha" }
                        || item.ProviderId != provider || item.Id is null || item.Id.EndsWith('/')
                        || !ValidId(item.Id, AgentProfile.ModelMaxLength - provider.Length - 1)) continue;
                    var model = $"{provider}/{item.Id}";
                    if (!seen.Add(model)) continue;
                    var variants = (item.Variants ?? []).Select(x => x?.Id).OfType<string>()
                        .Where(id => ValidId(id, AgentProfile.VariantMaxLength))
                        .Distinct(StringComparer.Ordinal).ToArray();
                    models.Add(new(profile.Mode, model, variants));
                }
            }
            return new(models, false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(defaults, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            return new(defaults, true);
        }
    }

    private static bool ValidId(string value, int limit) =>
        value.Length > 0 && value.Length <= limit && !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));

    // В Model.Info могут быть заголовки и параметры доступа. Читаем только поля для выбора модели.
    private sealed record Catalog(Model?[]? Data);
    private sealed record Model([property: JsonPropertyName("providerID")] string? ProviderId, string? Id,
        string? Type, string? Status, bool Enabled, Variant?[]? Variants);
    private sealed record Variant(string? Id);
}
