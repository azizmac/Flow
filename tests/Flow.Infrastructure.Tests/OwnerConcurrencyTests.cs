using Flow.Application.Features.Users.Commands.UserChangeRoleCommand;
using Flow.Application.Features.Users.Commands.UserCreateCommand;
using Flow.Application.Features.Users.Commands.UserDeactivateCommand;
using Flow.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Flow.Infrastructure.Tests;

// Своя БД: в общей коллекции другие тесты могут создавать дополнительных владельцев.
public sealed class OwnerConcurrencyTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _db;
    public OwnerConcurrencyTests(PostgresFixture db) => _db = db;

    [Fact]
    public async Task Only_One_Of_Promotion_And_Deactivation_Can_Succeed()
    {
        var owner = await _db.QueryAsync(db => db.Users.Where(u => u.Role == UserRole.Owner).Select(u => u.Id).SingleAsync());
        var target = (await _db.SendAsync(new UserCreateCommand(owner, "candidate", "candidate@example.org",
            "Candidate", "Member", "correct horse battery"))).Response!.Id;
        var promote = new UserChangeRoleCommand(owner, target, UserRole.Owner);
        var disable = new UserDeactivateCommand(owner, target);
        var errors = await Task.WhenAll(Record.ExceptionAsync(() => _db.SendAsync(promote)),
            Record.ExceptionAsync(() => _db.SendAsync(disable)));
        Assert.IsType<InvalidOperationException>(Assert.Single(errors.OfType<Exception>()));
        var user = await _db.QueryAsync(db => db.Users.SingleAsync(u => u.Id == target));
        if (user.Role == UserRole.Owner)
        {
            Assert.True(user.IsActive);
            await _db.SendAsync(new UserChangeRoleCommand(owner, target, UserRole.Member));
            await _db.SendAsync(disable);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => _db.SendAsync(promote));
    }

    [Fact]
    public async Task Two_owners_cannot_demote_themselves_at_the_same_time()
    {
        var first = PostgresFixture.OwnerId;
        var second = (await _db.SendAsync(new UserCreateCommand(first, "owner2", "owner2@example.org",
            "Second", "Owner", "correct horse battery"))).Response!.Id;
        await _db.SendAsync(new UserChangeRoleCommand(first, second, UserRole.Owner));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Exception?> Demote(Guid id)
        {
            await start.Task;
            return await Record.ExceptionAsync(() => _db.SendAsync(new UserChangeRoleCommand(id, id, UserRole.Member)));
        }

        var attempts = new[] { Demote(first), Demote(second) };
        start.SetResult();
        var results = await Task.WhenAll(attempts);
        var refusal = Assert.IsType<InvalidOperationException>(Assert.Single(results.OfType<Exception>()));
        Assert.Contains("последнего Owner", refusal.Message);
        Assert.Equal(1, await _db.QueryAsync(db => db.Users.CountAsync(u => u.Role == UserRole.Owner)));
    }
}
