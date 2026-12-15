using System.Text.Encodings.Web;
using System.Text.Json;
using Flow.Application.Abstractions;
using Flow.Application.Exceptions;
using Flow.Application.Features.Agents;
using Flow.Application.Features.Agents.Commands;
using Flow.Domain.Entities;
using Flow.Domain.Entities.Ai;
using Flow.Shared.Contracts.Ai;
using MediatR;
using ExpectedMode = Flow.Shared.Contracts.Agents.AgentMode;

namespace Flow.Application.Features.Ai;

internal sealed class SpecHandler(AiAccess access, ISpecStore store, IAiDraftProtector protector,
    IBoardRepository boards, IAgentModels models, IAgentModelCatalog catalog, IMemoryStore memory, IAiKnowledge knowledge,
    SpecGenerator generator, IUnitOfWork work) :
    IRequestHandler<DraftAiSpec, AiDraftResponse>, IRequestHandler<SaveAiSpec, AiSpecResponse>,
    IRequestHandler<ReadAiSpec, AiSpecResponse>, IRequestHandler<ListAiSpecs, IReadOnlyList<AiSpecSummary>>,
    IRequestHandler<DecomposeAiSpec, AiPlanResponse>, IRequestHandler<GenerateAiDiagram, AiDiagramResponse>
{
    private sealed record Draft(Guid Id, AiPartition Owner, Guid? ParentId, AgentMode Mode, string Model,
        int Iteration, string Markdown, List<AiExcerpt> Excerpts, string[] Remarks,
        string? SelectedModel = null, string? Variant = null)
    {
        internal AgentProfile Profile => new(Mode, SelectedModel, Variant);
    }

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private async Task<AiSpec> GetAsync(AiPartition owner, Guid id, CancellationToken token, bool latest = true)
    {
        var spec = await store.FindAsync(owner, id, token) ?? throw new ProjectNotFoundException();
        if (latest && !await store.IsLatestAsync(spec, token)) throw new AiSpecConflictException();
        return spec;
    }

    private static AiSpecResponse Response(AiSpec spec) => new(spec.Id, spec.BoardId, spec.Version, spec.ParentId,
        spec.CreatedAt, spec.Markdown, JsonSerializer.Deserialize<AiSpecSource[]>(spec.Sources)!,
        JsonSerializer.Deserialize<string[]>(spec.Remarks)!,
        spec.Template == SpecGenerator.SubscriptionTemplate ? ExpectedMode.Subscription : ExpectedMode.Local);

    public async Task<AiSpecResponse> Handle(ReadAiSpec query, CancellationToken token)
    {
        var owner = new AiPartition(query.ActorId, query.BoardId);
        await access.CheckAsync(owner, null, token);
        return Response(await GetAsync(owner, query.SpecId, token, latest: false));
    }

    public async Task<IReadOnlyList<AiSpecSummary>> Handle(ListAiSpecs query, CancellationToken token)
    {
        var owner = new AiPartition(query.ActorId, query.BoardId);
        await access.CheckAsync(owner, null, token);
        return await store.ListAsync(owner, token);
    }

    private Draft Open(string value, AiPartition owner)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 300000)
            throw new ArgumentException("Некорректный черновик.");
        var draft = JsonSerializer.Deserialize<Draft>(protector.Unprotect(value));
        if (draft?.Owner != owner) throw new ProjectNotFoundException();
        return draft;
    }

    private async Task<Board> GenerationAsync(AiPartition owner, ExpectedMode? expected,
        CancellationToken token)
    {
        var profile = await access.CheckAsync(owner, null, token);
        AgentRequestGuard.CheckMode(profile.Mode, expected);
        var board = await boards.GetByIdAsync(owner.BoardId, token) ?? throw new ProjectNotFoundException();
        if (board.GetAgentProfile() != profile) throw new AiSpecConflictException();
        if (profile.Mode == AgentMode.Subscription && board.Visibility != BoardVisibility.Open)
            throw new InvalidOperationException("Для ТЗ закрытого проекта выберите локальную модель.");
        return board;
    }

    private async Task<(AgentProfile Selected, string AuditModel)> SelectAsync(AgentProfile profile,
        string? model, string? variant, CancellationToken token)
    {
        var configured = profile.Mode == AgentMode.Local ? models.LocalModel : models.SubscriptionModel;
        if (configured is null) throw new InvalidOperationException("Модель проекта недоступна.");
        var selected = await AgentModelSelection.ResolveAsync(profile, model, variant, models, catalog, token);
        var name = selected.Model ?? configured;
        return (selected, selected.Variant is null ? name : $"{name} [{selected.Variant}]");
    }

    private async Task CheckInputAsync(AiSpec spec, AgentMode mode, CancellationToken token)
    {
        if (mode == AgentMode.Subscription && spec.Template != SpecGenerator.SubscriptionTemplate)
            throw new InvalidOperationException("Локальное ТЗ нельзя передать внешнему провайдеру.");
        await knowledge.CheckAsync(spec.BoardId, Response(spec).Sources, token);
    }

    // Подготовка снимка может занять время. Сверяем границу передачи заново перед сетью и выдачей.
    private async Task CheckProfileAsync(AiPartition owner, AgentProfile profile, CancellationToken token)
    {
        if (await access.CheckAsync(owner, null, token) != profile ||
            profile.Mode == AgentMode.Subscription && !await store.AllowsSubscriptionAsync(owner.BoardId, token))
            throw new AiSpecConflictException("Настройки проекта изменились. Обновите страницу.");
    }

    public async Task<AiDraftResponse> Handle(DraftAiSpec command, CancellationToken token)
    {
        var request = command.Request;
        var owner = new AiPartition(command.ActorId, request.BoardId);
        var board = await GenerationAsync(owner, request.ExpectedMode, token);
        if (string.IsNullOrWhiteSpace(request.Question) || request.Question.Length > 4000 || request.Question.Contains('\0'))
            throw new ArgumentException("Опишите задачу в пределах 4000 символов.");

        var previous = request.DraftToken is null ? null : Open(request.DraftToken, owner);
        var profile = board.GetAgentProfile();
        if (previous != null && (previous.Profile != profile || previous.ParentId != request.ParentId))
            throw new AiSpecConflictException();
        if (previous?.Iteration >= 3)
            throw new InvalidOperationException("Достигнут предел в три уточнения. Сохраните версию.");

        var parent = request.ParentId is { } id ? await GetAsync(owner, id, token) : null;
        if (parent != null) await CheckInputAsync(parent, board.AgentMode, token);
        var (selected, model) = await SelectAsync(profile, request.Model, request.Variant, token);

        var local = board.AgentMode == AgentMode.Local;
        var excerpts = previous?.Excerpts ?? await knowledge.FindAsync(board.Id, request.Question, local, token);
        if (previous == null && parent != null)
        {
            // Сохраняем происхождение цитат в новой версии, даже если уточнение не повторяет ключевые слова.
            var inherited = Response(parent).Sources.Select(s => new AiExcerpt(s, "Источник предыдущей версии ТЗ."));
            excerpts = excerpts.Concat(inherited).DistinctBy(x => x.Source.Key).Take(5).ToList();
        }
        var sources = excerpts.Select(x => x.Source).ToArray();
        var facts = local ? (await memory.MemoryAsync(owner, null, null, token)).Select(f => f.Content).ToArray() : [];
        await knowledge.CheckAsync(board.Id, sources, token);
        await CheckProfileAsync(owner, profile, token);
        var (markdown, remarks) = await generator.DraftAsync(selected, request.Question,
            previous?.Markdown ?? parent?.Markdown, excerpts, facts, token);
        await CheckProfileAsync(owner, profile, token);
        await knowledge.CheckAsync(board.Id, sources, token);

        // Модель фиксируем для аудита, а сверку при уточнении и сохранении ведём по настройкам проекта.
        var draft = new Draft(Guid.NewGuid(), owner, parent?.Id, board.AgentMode, model,
            (previous?.Iteration ?? -1) + 1, markdown, excerpts, remarks, profile.Model, profile.Variant);
        return new AiDraftResponse(markdown, sources, remarks, draft.Iteration, protector.Protect(JsonSerializer.Serialize(draft, Compact)));
    }

    public async Task<AiSpecResponse> Handle(SaveAiSpec command, CancellationToken token)
    {
        var owner = new AiPartition(command.ActorId, command.Request.BoardId);
        var draft = Open(command.Request.DraftToken, owner);
        AiSpec? saved = null;
        await work.InTransactionAsync(async () =>
        {
            await store.LockBoardAsync(owner.BoardId, token);
            await CheckProfileAsync(owner, draft.Profile, token);
            saved = await store.FindAsync(owner, draft.Id, token);
            if (saved != null) return;
            var parent = draft.ParentId is { } id ? await GetAsync(owner, id, token) : null;
            var sources = draft.Excerpts.Select(e => e.Source).ToArray();
            await knowledge.CheckAsync(owner.BoardId, sources, token);
            saved = AiSpec.Save(draft.Id, owner.BoardId, owner.ActorId, parent, SpecGenerator.Sections(draft.Markdown)[0],
                draft.Markdown, JsonSerializer.Serialize(sources), JsonSerializer.Serialize(draft.Remarks), draft.Model,
                draft.Mode == AgentMode.Local ? SpecGenerator.LocalTemplate : SpecGenerator.SubscriptionTemplate);
            store.Add(saved);
            await work.SaveChangesAsync(token);
        }, token);
        return Response(saved!);
    }

    private async Task<(Board Board, AiSpec Spec, AgentProfile Selected, string AuditModel)> PrepareVersionAsync(
        AiPartition owner, Guid specId, ExpectedMode? expected, string? model, string? variant, CancellationToken token)
    {
        var board = await GenerationAsync(owner, expected, token);
        var spec = await GetAsync(owner, specId, token);
        await CheckInputAsync(spec, board.AgentMode, token);
        var profile = board.GetAgentProfile();
        var (selected, auditModel) = await SelectAsync(profile, model, variant, token);
        await CheckProfileAsync(owner, profile, token);
        return (board, spec, selected, auditModel);
    }

    public async Task<AiDiagramResponse> Handle(GenerateAiDiagram command, CancellationToken token)
    {
        var request = command.Request;
        var owner = new AiPartition(command.ActorId, request.BoardId);
        var (board, spec, selected, _) = await PrepareVersionAsync(owner, command.SpecId,
            request.ExpectedMode, request.Model, request.Variant, token);
        var diagram = await generator.DiagramAsync(selected, spec.Markdown, token);
        await CheckProfileAsync(owner, board.GetAgentProfile(), token);
        if (!await store.IsLatestAsync(spec, token)) throw new AiSpecConflictException();
        await CheckInputAsync(spec, board.AgentMode, token);
        return diagram;
    }

    public async Task<AiPlanResponse> Handle(DecomposeAiSpec command, CancellationToken token)
    {
        var request = command.Request;
        var owner = new AiPartition(command.ActorId, request.BoardId);
        var (board, spec, selected, model) = await PrepareVersionAsync(owner, command.SpecId,
            request.ExpectedMode, request.Model, request.Variant, token);
        var profile = board.GetAgentProfile();
        var items = await generator.PlanAsync(board, selected, spec.Markdown, token);
        var plan = AiPlan.Review(spec.Id, JsonSerializer.Serialize(items), model, SpecGenerator.PlanTemplate);
        await work.InTransactionAsync(async () =>
        {
            await store.LockBoardAsync(owner.BoardId, token);
            await CheckProfileAsync(owner, profile, token);
            if (!await store.IsLatestAsync(spec, token)) throw new AiSpecConflictException();
            await CheckInputAsync(spec, board.AgentMode, token);
            (await store.PreviewAsync(spec.Id, token))?.Supersede();
            store.Add(plan);
            await work.SaveChangesAsync(token);
        }, token);
        return new AiPlanResponse(plan.Id, spec.Id, spec.Version, items);
    }
}
