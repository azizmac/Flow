using System.Net;
using Flow.Auth.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Flow.Auth.Tests;

// Отдельный хост и база, так как этот сценарий меняет пароль владельца.
public sealed class BootstrapPasswordTests(AuthFixture auth) : IClassFixture<AuthFixture>
{
    [Fact]
    public async Task Initial_Owner_Must_Change_Password_Before_Ui_And_OAuth()
    {
        using var client = auth.CreateClient();
        using var login = await LoginPage.PostAsync(client, "admin", "admin", "/boards");
        Assert.Equal(ChangePasswordPage.Path, ChangePasswordPage.PathOf(login.Headers.Location!));

        using var page = await client.GetAsync(login.Headers.Location);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Напомнить позже", html);
        Assert.DoesNotContain("handler=Skip", html);
        Assert.DoesNotContain("handler=Keep", html);
        using var skip = await ChangePasswordPage.PostActionAsync(client, "Skip", "/boards");
        Assert.Equal(HttpStatusCode.Forbidden, skip.StatusCode);
        using var keep = await ChangePasswordPage.PostActionAsync(client, "Keep", "/boards");
        Assert.Null(keep.Headers.Location);

        foreach (var path in new[] { "/", "/boards", "/tasks?view=board", "/settings", "/swagger/index.html" })
        {
            using var blocked = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, blocked.StatusCode);
            Assert.Equal(ChangePasswordPage.Path, ChangePasswordPage.PathOf(blocked.Headers.Location!));
            Assert.Equal(path, QueryHelpers.ParseQuery(ChangePasswordPage.QueryOf(blocked.Headers.Location!))["ReturnUrl"].ToString());
        }

        using var negotiation = await client.PostAsync("/_blazor/negotiate?negotiateVersion=1", null);
        Assert.Equal(HttpStatusCode.Forbidden, negotiation.StatusCode);
        using var health = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using var api = await client.GetAsync("/api/users/me");
        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);

        var authorizeUrl = PasswordChangePolicyTests.AuthorizeUrl;
        using var blockedOAuth = await client.GetAsync(authorizeUrl);
        Assert.Equal(ChangePasswordPage.Path, ChangePasswordPage.PathOf(blockedOAuth.Headers.Location!));

        const string chosen = "first chosen password";
        using var changed = await ChangePasswordPage.PostAsync(client, "admin", chosen, chosen, "/boards");
        Assert.Equal("/boards", changed.Headers.Location!.ToString());
        using var ui = await client.GetAsync("/boards");
        Assert.Equal(HttpStatusCode.OK, ui.StatusCode);
        using var authorize = await client.GetAsync(authorizeUrl);
        Assert.StartsWith(AuthFixture.ClientRedirectUri, authorize.Headers.Location!.ToString());
        Assert.True(QueryHelpers.ParseQuery(authorize.Headers.Location.Query).ContainsKey("code"));

        await using var scope = auth.CreateScope();
        var owner = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>()
            .FindByIdAsync(AuthFixture.BootstrapId.ToString());
        Assert.False(owner!.MustChangePassword);
        Assert.Null(owner.PasswordRiskAcceptedAt);
    }
}
