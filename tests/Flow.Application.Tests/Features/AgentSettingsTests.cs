using Flow.Application.Abstractions;
using Flow.Application.Exceptions;
using Flow.Application.Features.Agents;
using Flow.Application.Features.Boards.Commands.BoardMemberSetCommand;
using Flow.Domain.Entities;
using Flow.Shared.Contracts.Agents;
using Xunit;
using AgentMode = Flow.Shared.Contracts.Agents.AgentMode;
using DomainMode = Flow.Domain.Entities.AgentMode;

namespace Flow.Application.Tests.Features;

public class AgentSettingsTests
{
    private static readonly Guid Owner = TestMediatorFactory.OwnerId;
    private sealed record Models(string? SubscriptionModel = "provider/remote") : IAgentModels
    {
        public string LocalModel => "lmstudio/local";
    }

    [Fact]
    public async Task Switch_Only_Changes_One_Project_And_Skips_Redundant_Writes()
    {
        var models = new Models();
        var (mediator, boards, _, unit) = TestMediatorFactory.CreateWithAgentModels(models);
        var first = Board.Create("Первый", "AA");
        var second = Board.Create("Второй", "BB");
        boards.Add(first);
        boards.Add(second);
        var initial = new AgentSettingsResponse(AgentMode.Local, models.LocalModel, models.SubscriptionModel, true);
        var read = new GetAgentSettingsQuery(Owner, first.Id);
        Assert.Equal(initial, await mediator.Send(read));

        var change = new UpdateAgentSettingsCommand(Owner, first.Id, AgentMode.Subscription);
        var updated = await mediator.Send(change);
        Assert.Equal(initial with { Mode = AgentMode.Subscription }, updated);
        Assert.Equal(updated, await mediator.Send(read));
        Assert.Equal(initial, await mediator.Send(new GetAgentSettingsQuery(Owner, second.Id)));
        Assert.Equal(updated, await mediator.Send(change));
        Assert.Equal(1, unit.SaveCount);

        Assert.Equal(initial, await mediator.Send(change with { Mode = AgentMode.Local }));
        Assert.Equal(2, unit.SaveCount);
    }

    [Fact]
    public async Task Disabled_Subscription_Cannot_Be_Selected_But_Allows_Returning_To_Local()
    {
        var (mediator, boards, _, unit) = TestMediatorFactory.CreateWithAgentModels(new Models(null));
        var board = Board.Create("Проект", "FL");
        boards.Add(board);
        var change = new UpdateAgentSettingsCommand(Owner, board.Id, AgentMode.Subscription);
        await Assert.ThrowsAsync<InvalidOperationException>(() => mediator.Send(change));
        Assert.Equal(DomainMode.Local, board.AgentMode);
        Assert.Equal(0, unit.SaveCount);

        // Администратор мог выключить подписку на сервере после её выбора в проекте.
        board.SetAgentMode(DomainMode.Subscription);
        var settings = await mediator.Send(new GetAgentSettingsQuery(Owner, board.Id));
        Assert.Null(settings.SubscriptionModel);
        Assert.Equal(AgentMode.Subscription, settings.Mode);
        Assert.Equal(AgentMode.Local, (await mediator.Send(change with { Mode = AgentMode.Local })).Mode);
    }

    [Fact]
    public async Task Reject_Unknown_Mode_In_Command_And_Domain()
    {
        var (mediator, boards, _, unit) = TestMediatorFactory.CreateWithAgentModels(new Models());
        var board = Board.Create("Проект", "FL");
        boards.Add(board);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            mediator.Send(new UpdateAgentSettingsCommand(Owner, board.Id, (AgentMode)42)));
        Assert.Throws<ArgumentException>(() => board.SetAgentMode((DomainMode)42));
        Assert.Equal(DomainMode.Local, board.AgentMode);
        Assert.Equal(0, unit.SaveCount);
    }

    [Fact]
    public async Task Reading_Requires_Project_Access_And_Writing_Requires_ManageGit()
    {
        var (mediator, boards, users, unit) = TestMediatorFactory.CreateWithAgentModels(new Models());
        var board = Board.Create("Проект", "FL");
        boards.Add(board);
        var user = User.Create("dev", "dev@example.com", "Тест", "Тестов");
        user.ChangeRole(UserRole.Developer);
        users.Add(user);
        var read = new GetAgentSettingsQuery(user.Id, board.Id);
        var write = new UpdateAgentSettingsCommand(user.Id, board.Id, AgentMode.Subscription);
        Assert.Equal(AgentMode.Local, (await mediator.Send(read)).Mode);
        await Assert.ThrowsAsync<ForbiddenException>(() => mediator.Send(write));
        board.SetVisibility(BoardVisibility.Private);
        await Assert.ThrowsAsync<ProjectNotFoundException>(() => mediator.Send(read));
        await Assert.ThrowsAsync<ProjectNotFoundException>(() => mediator.Send(write));
        Assert.Equal(0, unit.SaveCount);

        await mediator.Send(new BoardMemberSetCommand(Owner, board.Id, user.Id, ProjectRole.Admin));
        Assert.Equal(AgentMode.Subscription, (await mediator.Send(write)).Mode);
        user.Deactivate();
        await Assert.ThrowsAsync<UnauthorizedActorException>(() => mediator.Send(read));
        await Assert.ThrowsAsync<UnauthorizedActorException>(() => mediator.Send(write));
    }
}
