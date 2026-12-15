using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Flow.Application.Abstractions;
using Flow.Domain.Entities;
using Flow.Infrastructure.Repositories;
using Microsoft.Extensions.Logging;

namespace Flow.Infrastructure.OpenCode;

/// <summary>HTTP-клиент к V2 API OpenCode.</summary>
internal sealed class OpenCodeClient(IHttpClientFactory clients, OpenCodeOptions options, RepositoryWorkspaceOptions workspace, ILogger<OpenCodeClient> logger) : IFlowAgentClient
{
    public const string HttpClientName = "flow-opencode";

    public async Task<OpenCodeAnswer> AskAsync(FlowAgentRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Question))
            throw new ArgumentException("Вопрос к OpenCode не задан.", nameof(request));

        new AgentProfile(request.Mode, request.Model, request.Variant).Validate();
        var (providerId, modelId) = options.Resolve(request.Mode);
        if (request.Model is { } selected)
        {
            // Сменить провайдера через сохранённый идентификатор нельзя. Внутри id модели возможен свой '/'.
            if (!selected.StartsWith(providerId + "/", StringComparison.Ordinal))
                throw new InvalidOperationException("Провайдер модели не соответствует режиму проекта. Обновите настройки OpenCode.");
            modelId = selected[(providerId.Length + 1)..];
        }
        var client = clients.CreateClient(HttpClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)));
        Session? session = null;

        try
        {
            session = await CreateSessionAsync(client, workspace.AgentWorkspaceRoot,
                new ModelReference(providerId, modelId, request.Variant), timeout.Token);

            using (var promptResponse = await client.PostAsJsonAsync(
                       $"api/session/{session.Id}/prompt",
                       new PromptRequest(request.Question.Trim()),
                       timeout.Token))
            {
                promptResponse.EnsureSuccessStatusCode();
            }

            await WaitForAnswerAsync(client, session.Id, timeout.Token);

            var messages = await client.GetFromJsonAsync<MessagesResponse>(
                $"api/session/{session.Id}/message?type=assistant&order=desc&limit=1",
                timeout.Token);

            var answer = string.Join("\n\n", (messages?.Data ?? [])
                .SelectMany(message => message.Content ?? [])
                .Where(part => part.Type == "text" && !string.IsNullOrWhiteSpace(part.Text))
                .Select(part => part.Text));

            if (string.IsNullOrWhiteSpace(answer))
                throw new InvalidDataException("OpenCode returned no assistant text.");

            return new OpenCodeAnswer(session.Id, answer);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (session is not null)
                await TryInterruptAsync(client, session.Id);
            throw;
        }
        catch (OperationCanceledException)
        {
            if (session is not null)
                await TryInterruptAsync(client, session.Id);
            throw new TimeoutException("OpenCode не успел завершить анализ за отведённое время.");
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            if (session is not null)
                await TryInterruptAsync(client, session.Id);
            logger.LogWarning("OpenCode returned an empty or malformed response for session {SessionId}", session?.Id);
            throw new HttpRequestException(
                "OpenCode не вернул ответ. Проверьте доступность модели и вход через OpenCode CLI.", exception);
        }
        catch (HttpRequestException exception)
        {
            if (session is not null)
                await TryInterruptAsync(client, session.Id);
            logger.LogWarning("OpenCode request failed for {Provider}/{Model} ({Status}, {Error})",
                providerId, modelId, exception.StatusCode, exception.HttpRequestError);
            var message = exception.StatusCode switch
            {
                null => "Нет связи с OpenCode. Проверьте адрес сервера и запуск opencode serve.",
                System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden =>
                    "OpenCode отклонил запрос. Проверьте пароль сервера и авторизацию провайдера.",
                System.Net.HttpStatusCode.NotFound =>
                    "OpenCode не нашёл ресурс. Проверьте версию сервера (нужна v2) и выбранную модель.",
                _ => "Ошибка OpenCode. Проверьте доступность выбранной модели и авторизацию провайдера."
            };
            throw new HttpRequestException(message, exception, exception.StatusCode);
        }
    }

    private static async Task WaitForAnswerAsync(HttpClient client, string sessionId, CancellationToken token)
    {
        var path = $"api/session/{sessionId}";
        using var wait = await client.PostAsync($"{path}/wait", null, token);
        if (wait.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            wait.EnsureSuccessStatusCode();
            return;
        }

        // В 2.4.5 prompt возвращает сообщение пользователя, а итог становится доступен в сессии.
        // Не повторяем prompt и не показываем незавершённый ответ.
        while (true)
        {
            var state = await client.GetFromJsonAsync<SessionResponse>(path, token);
            if (state?.Data?.Id != sessionId) throw new InvalidDataException("Unexpected OpenCode session.");
            switch (state.Data.Outcome)
            {
                case "succeeded": return;
                case null or "running" or "pending":
                    await Task.Delay(TimeSpan.FromMilliseconds(500), token);
                    break;
                default: throw new InvalidDataException("OpenCode did not complete successfully.");
            }
        }
    }

    private static async Task<Session> CreateSessionAsync(HttpClient client, string workspaceDirectory,
        ModelReference model, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync(
            "api/session",
            new CreateSessionRequest(
                "Вопрос по исходному коду",
                model,
                new LocationReference(workspaceDirectory),
                "plan",
                [new("*", "*", "deny")]),
            cancellationToken);

        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<SessionResponse>(cancellationToken);
        if (string.IsNullOrWhiteSpace(payload?.Data?.Id) || payload.Data.Id.Length > 128 ||
            payload.Data.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-'))
            throw new InvalidDataException("OpenCode returned no session ID.");
        var session = payload.Data;
        if (session.Agent != "plan" || session.Model != model ||
            session.Permissions is not [{ Action: "*", Resource: "*", Effect: "deny" }])
            throw new InvalidDataException("OpenCode did not confirm the requested model or permissions.");
        return session;
    }

    private async Task TryInterruptAsync(HttpClient client, string sessionId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await client.PostAsync($"api/session/{sessionId}/interrupt", null, timeout.Token);
            if (!response.IsSuccessStatusCode)
                logger.LogWarning("OpenCode did not interrupt session {SessionId}: {StatusCode}", sessionId, response.StatusCode);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not interrupt OpenCode session {SessionId}", sessionId);
        }
    }

    private sealed record CreateSessionRequest(
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("model")] ModelReference Model,
        [property: JsonPropertyName("location")] LocationReference Location,
        [property: JsonPropertyName("agent")] string Agent,
        [property: JsonPropertyName("permissions")] IReadOnlyList<PermissionRule> Permissions);

    private sealed record PermissionRule(
        [property: JsonPropertyName("action")] string Action,
        [property: JsonPropertyName("resource")] string Resource,
        [property: JsonPropertyName("effect")] string Effect);

    private sealed record ModelReference(
        [property: JsonPropertyName("providerID")] string ProviderId,
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("variant"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Variant);

    private sealed record LocationReference([property: JsonPropertyName("directory")] string Directory);

    private sealed record PromptRequest([property: JsonPropertyName("text")] string Text);

    private sealed record SessionResponse([property: JsonPropertyName("data")] Session? Data);

    private sealed record Session([property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("outcome")] string? Outcome,
        [property: JsonPropertyName("agent")] string? Agent,
        [property: JsonPropertyName("model")] ModelReference? Model,
        [property: JsonPropertyName("permissions")] PermissionRule[]? Permissions);

    private sealed record MessagesResponse([property: JsonPropertyName("data")] IReadOnlyList<AssistantMessage>? Data);

    private sealed record AssistantMessage(
        [property: JsonPropertyName("content")] IReadOnlyList<AssistantContent>? Content);

    private sealed record AssistantContent(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("text")] string? Text);
}
