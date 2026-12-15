using System.Security.Cryptography;
using System.Text.Json;
using Flow.Application.Abstractions;
using Flow.Application.Exceptions;
using Flow.Application.Features.Tasks;
using Flow.Application.Features.Tasks.Commands.TaskCreateCommand;
using Flow.Application.Security;
using Flow.Domain.Entities.Ai;
using Flow.Shared.Contracts.Ai;
using MediatR;

namespace Flow.Application.Features.Ai;

internal sealed class ApplyAiPlanHandler(AiAccess access, ISpecStore store, IAiKnowledge knowledge,
    ActorResolver actors, IProjectAccess projects, IPermissionService permissions, ISender sender, IUnitOfWork work)
    : IRequestHandler<ApplyAiPlan, AiApplyResponse>
{
    public async Task<AiApplyResponse> Handle(ApplyAiPlan command, CancellationToken token)
    {
        try { return await ApplyAsync(command, token); }
        catch (Exception ex) when (ex is ForbiddenException or ProjectNotFoundException or UnauthorizedActorException
            or ArgumentException or InvalidOperationException or AiSpecConflictException)
        {
            store.RecordRejection(command, ex.GetType().Name);
            throw;
        }
    }

    private async Task<AiApplyResponse> ApplyAsync(ApplyAiPlan command, CancellationToken token)
    {
        var request = command.Request;
        var owner = new AiPartition(command.ActorId, request.BoardId);
        if (request.OperationId == Guid.Empty || request.Selected is not { Count: >= 1 and <= 20 } ||
            request.Selected.Any(string.IsNullOrWhiteSpace) || request.Selected.Distinct().Count() != request.Selected.Count ||
            request.Values?.Any(pair => !request.Selected.Contains(pair.Key) || pair.Value == null) == true)
            throw new ArgumentException("Подтвердите выбранные пункты плана и задайте идентификатор операции.");

        var hash = SelectionHash(request);
        Dictionary<string, Guid> created = new();
        await work.InTransactionAsync(async () =>
        {
            await store.LockBoardAsync(owner.BoardId, token);
            await access.CheckAsync(owner, null, token);
            var actor = await actors.ResolveAsync(owner.ActorId, token);
            permissions.EnsureCanCreateTask(await projects.GetAsync(actor, owner.BoardId, token));
            var spec = await store.FindAsync(owner, command.SpecId, token) ?? throw new ProjectNotFoundException();
            if (request.Version != spec.Version || !await store.IsLatestAsync(spec, token))
                throw new AiSpecConflictException();
            var plan = await store.PlanAsync(spec.Id, request.PlanId, token) ?? throw new AiSpecConflictException();
            var receipt = await store.ReceiptAsync(owner.BoardId, plan.Id, request.OperationId, token);
            if (receipt != null)
            {
                if (receipt.PlanId != plan.Id || receipt.OperationId != request.OperationId || receipt.SelectionHash != hash)
                    throw new AiSpecConflictException("План или идентификатор операции уже использован.");
                var ids = JsonSerializer.Deserialize<Dictionary<string, Guid>>(receipt.Result)!;
                created = JsonSerializer.Deserialize<AiPlanItem[]>(plan.Items)!.Where(i => ids.ContainsKey(i.Key))
                    .ToDictionary(i => i.Key, i => ids[i.Key]);
                return;
            }

            if (plan.State != AiPlanState.Reviewed) throw new AiSpecConflictException();
            await knowledge.CheckAsync(owner.BoardId, JsonSerializer.Deserialize<AiSpecSource[]>(spec.Sources)!, token);
            var items = JsonSerializer.Deserialize<AiPlanItem[]>(plan.Items)!
                .Where(i => request.Selected.Contains(i.Key)).ToArray();
            if (items.Length != request.Selected.Count || items.Any(i =>
                    i.ParentKey is { } key && !request.Selected.Contains(key)))
                throw new ArgumentException("Выберите только пункты текущего плана вместе с их родителями.");

            // Порядок задаётся сохранённым планом. Хендлер создания работает внутри общей транзакции.
            var sections = SpecGenerator.Sections(spec.Markdown);
            foreach (var item in items)
            {
                var section = item.SectionNumber;
                if (section < 1 || section > sections.Length || sections[section - 1] != item.Section)
                    throw new AiSpecConflictException();
                var link = $"/boards/{owner.BoardId}/specs/{spec.Id}#section-{section}";
                var description = $"{item.Description}\n\n[ТЗ v{spec.Version}, раздел {section}]({link})";
                var values = request.Values?.GetValueOrDefault(item.Key);
                var task = await sender.Send(new TaskCreateCommand(owner.ActorId, owner.BoardId, item.Title,
                    description, null, item.TypeId, values?.Priority?.ToDomainPriority(),
                    item.ParentKey is { } key ? created[key] : null, values?.CustomFields, values?.AssigneeId), token)
                    ?? throw new ProjectNotFoundException();
                created.Add(item.Key, task.Id);
            }
            store.Add(plan.Confirm(owner.ActorId, owner.BoardId, request.OperationId, hash, JsonSerializer.Serialize(created)));
            await work.SaveChangesAsync(token);
        }, token);
        return new AiApplyResponse(await store.ReadTasksAsync(owner.BoardId, created, token));
    }

    private static string SelectionHash(AiApplyRequest request)
    {
        var selection = request.Selected.Order(StringComparer.Ordinal).Select(key =>
        {
            var values = request.Values?.GetValueOrDefault(key);
            return new
            {
                key, values?.Priority, values?.AssigneeId,
                fields = values?.CustomFields?.OrderBy(f => f.Key).ToArray()
            };
        });
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(selection)));
    }
}
