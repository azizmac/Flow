using System.Text;
using Flow.Client.Markdown;
using Flow.Client.Services;
using Flow.Shared.Contracts.Agents;
using Flow.Shared.Contracts.Ai;
using Flow.Shared.Contracts.Boards;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace Flow.Client.Pages;

public partial class Specs
{
    [Parameter] public Guid BoardId { get; set; }
    [Parameter] public Guid? SpecId { get; set; }

    private enum Work { None, Load, Draft, Save, Plan, Diagram }

    private BoardResponse? _board;
    private AgentSettingsResponse? _agent;
    private IReadOnlyList<AiSpecSummary> _versions = [];
    private AiSpecResponse? _spec;
    private AiDraftResponse? _draft;
    private AiPlanResponse? _plan;
    private AiDiagramResponse? _diagram;
    private AgentRunSelection _selection;
    private Work _busy;
    private CancellationTokenSource? _pending;
    private string? _error;
    private string _question = "";
    private string? _download;
    private MarkupString _html;
    private string? _scrollTarget;

    private string? Markdown => _draft?.Markdown ?? _spec?.Markdown;
    private IReadOnlyList<AiSpecSource> Sources => _draft?.Sources ?? _spec?.Sources ?? [];
    private IReadOnlyList<string> Remarks => _draft?.Remarks ?? _spec?.Remarks ?? [];
    private string DocumentLabel => _draft is { Iteration: > 0 } ? $"Черновик · уточнение {_draft.Iteration} из 3"
        : _draft is not null ? "Черновик" : _spec is null ? "Новое ТЗ" : $"Версия {_spec.Version}";
    private string DownloadName => _draft is not null ? $"{_board!.Key}-draft.md" : $"{_board!.Key}-v{_spec!.Version}.md";
    private AiSpecSummary? NextVersion => SpecId is { } id ? _versions.FirstOrDefault(x => x.ParentId == id) : null;
    private bool Busy => _busy != Work.None;
    private string SubmitLabel => Markdown is null ? "Создать черновик" : "Уточнить ТЗ";
    private bool CanSubmit => CanGenerate && !Busy && !string.IsNullOrWhiteSpace(_question) && _draft is not { Iteration: >= 3 };
    private bool RequiresLocal => _board?.Visibility == BoardVisibility.Private || _spec?.Mode == AgentMode.Local;
    private bool CanGenerate => _agent is { Mode: AgentMode.Local, LocalModel: not null } ||
        _agent is { Mode: AgentMode.Subscription, SubscriptionModel: not null } && !RequiresLocal;

    private string VersionUrl(Guid id) => $"boards/{BoardId}/specs/{id}";

    private static string? TaskUrl(string? url) =>
        url?.StartsWith("/tasks/", StringComparison.Ordinal) == true && Guid.TryParseExact(url[7..], "D", out var id)
            ? $"tasks/{id}" : null;

    protected override Task OnParametersSetAsync()
    {
        if (_board?.Id == BoardId && _spec?.Id == SpecId) return Task.CompletedTask;
        return Load();
    }

    private Task Load()
    {
        Cancel();
        if (_board?.Id != BoardId || SpecId is null) _selection = default;
        _board = null;
        _agent = null;
        _spec = null;
        _versions = [];
        DiscardDraft();
        return Run(Work.Load, async token =>
        {
            var board = Api.GetBoard(BoardId, token);
            var settings = Api.GetAgentSettings(BoardId, token);
            await Task.WhenAll(board, settings, Access.EnsureCoversAsync([BoardId]));
            token.ThrowIfCancellationRequested();
            var project = await board;
            var agent = await settings;
            if (project.Value is null || agent.Value?.CanRun != true)
            {
                _error = project.Error ?? agent.Error ?? "Для работы с ТЗ нужно право запуска OpenCode в этом проекте.";
                return;
            }

            var versions = await Api.GetSpecs(BoardId, token);
            token.ThrowIfCancellationRequested();
            if (versions.Value is null)
            {
                _error = versions.Error;
                return;
            }
            if (SpecId is { } id)
            {
                var response = await Api.GetSpec(BoardId, id, token);
                token.ThrowIfCancellationRequested();
                if (response.Value is null)
                {
                    _error = response.Error;
                    return;
                }
                _spec = response.Value;
                RenderDocument();
                var fragment = new Uri(Nav.Uri).Fragment;
                if (fragment.StartsWith("#section-", StringComparison.Ordinal) && int.TryParse(fragment[9..], out var n))
                    _scrollTarget = $"section-{n}";
            }
            _versions = versions.Value.OrderByDescending(x => x.CreatedAt).ToArray();
            _board = project.Value;
            _agent = agent.Value;
        });
    }

    private Task OnQuestionKeyDown(KeyboardEventArgs args) =>
        (args.CtrlKey || args.MetaKey) && args.Key == "Enter" && !args.Repeat && CanSubmit
            ? Generate() : Task.CompletedTask;

    private Task Generate() => Run(Work.Draft, async token =>
    {
        var request = new AiDraftRequest(BoardId, _question.Trim(), SpecId, _draft?.DraftToken, _agent!.Mode,
            _selection.Model, _selection.Variant);
        var result = await Api.DraftSpec(request, token);
        token.ThrowIfCancellationRequested();
        if (result.Value is not null)
        {
            _draft = result.Value;
            _question = "";
            RenderDocument();
        }
        _error = result.Error;
        _scrollTarget = "spec-top";
    });

    private Task Save() => Run(Work.Save, async token =>
    {
        var result = await Api.SaveSpec(new(BoardId, _draft!.DraftToken), token);
        token.ThrowIfCancellationRequested();
        _error = result.Error;
        if (result.Value is { } saved) Nav.NavigateTo(VersionUrl(saved.Id));
    });

    private Task Preview() => Run(Work.Plan, async token =>
    {
        var result = await Api.DecomposeSpec(_spec!.Id, new(BoardId, _agent!.Mode, _selection.Model, _selection.Variant), token);
        token.ThrowIfCancellationRequested();
        _plan = result.Value;
        _error = result.Error;
    });

    private Task BuildDiagram() => Run(Work.Diagram, async token =>
    {
        var result = await Api.GenerateDiagram(_spec!.Id, new(BoardId, _agent!.Mode, _selection.Model, _selection.Variant), token);
        token.ThrowIfCancellationRequested();
        _diagram = result.Value;
        _error = result.Error;
        _scrollTarget = _diagram is null ? "spec-top" : "diagram-title";
    });

    private void DiscardDraft()
    {
        _error = null;
        _question = "";
        _draft = null;
        _plan = null;
        _diagram = null;
        RenderDocument();
        _scrollTarget = null;
    }

    private void RenderDocument()
    {
        _html = new(FlowMarkdown.ToHtml(Markdown, forAgentResponse: true, specSections: true));
        _download = Markdown is { } text
            ? "data:text/markdown;charset=utf-8;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(text))
            : null;
    }

    private void ClosePreview()
    {
        _plan = null;
        _diagram = null;
        _scrollTarget = "spec-top";
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_scrollTarget is not { } target) return;
        _scrollTarget = null;
        // Blazor меняет адрес без полной загрузки. Установка фокуса также озвучивает нужный раздел.
        await JS.InvokeVoidAsync("flow.focus", target);
    }

    // Смена версии и отмена запроса не должны подменить открытое ТЗ запоздалым ответом.
    private async Task Run(Work work, Func<CancellationToken, Task> action)
    {
        if (Busy) return;
        using var request = new CancellationTokenSource();
        _pending = request;
        _error = null;
        _busy = work;
        try
        {
            await action(request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (_pending == request)
            {
                _pending = null;
                _busy = Work.None;
            }
        }
    }

    private void Cancel()
    {
        _pending?.Cancel();
        _pending = null;
        _busy = Work.None;
    }

    public void Dispose() => Cancel();
}
