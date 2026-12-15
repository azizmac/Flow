using System.Net;
using Flow.Auth.Contracts;
using Flow.Auth.Data;
using Flow.Auth.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Flow.Auth.Tests;

/// <summary>Обязательная смена начального пароля (#26): bootstrap, созданные админом, сброшенные Owner'ом.</summary>
[Collection(AuthCollection.Name)]
public sealed class PasswordChangePolicyTests(AuthFixture auth)
{
    private const string Initial = "initial pass 123";
    private const string Chosen = "chosen by user 456";

    internal static string AuthorizeUrl => "/connect/authorize?" + new FormUrlEncodedContent(new Dictionary<string, string>
    {
        ["client_id"] = "flow-client",
        ["redirect_uri"] = AuthFixture.ClientRedirectUri,
        ["response_type"] = "code",
        ["scope"] = "openid profile email offline_access flow-api",
        ["code_challenge"] = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM",
        ["code_challenge_method"] = "S256"
    }).ReadAsStringAsync().Result;

    [Fact]
    public async Task Bootstrap_User_Login_Should_Redirect_To_ChangePassword()
    {
        using var client = auth.CreateClient();

        using var login = await LoginPage.PostAsync(client, "admin", "admin", "/connect/authorize?x=1");

        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal(ChangePasswordPage.Path, ChangePasswordPage.PathOf(login.Headers.Location!));
        Assert.Equal("/connect/authorize?x=1", QueryHelpers.ParseQuery(ChangePasswordPage.QueryOf(login.Headers.Location!))["ReturnUrl"].ToString());

        // Cookie есть, но authorize всё равно не выдаёт код, пока пароль не сменён.
        using var authorize = await client.GetAsync(AuthorizeUrl);
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        Assert.Equal(ChangePasswordPage.Path, ChangePasswordPage.PathOf(authorize.Headers.Location!));
    }

    [Fact]
    public async Task Admin_Created_Account_Must_Change_Password_Then_Gets_Code()
    {
        var account = await auth.CreateAccountAsync("must-change", Initial, mustChangePassword: true);
        Assert.True(account.MustChangePassword);
        using var client = auth.CreateClient();

        using var login = await LoginPage.PostAsync(client, "must-change", Initial, "/");
        Assert.Equal(ChangePasswordPage.Path, ChangePasswordPage.PathOf(login.Headers.Location!));

        using var mismatch = await ChangePasswordPage.PostAsync(client, Initial, Chosen, Chosen + "x", "/");
        Assert.Contains("не совпадают", await mismatch.Content.ReadAsStringAsync());

        using var tooShort = await ChangePasswordPage.PostAsync(client, Initial, "short", "short", "/");
        Assert.Contains("не короче 8", await tooShort.Content.ReadAsStringAsync());

        using var wrongCurrent = await ChangePasswordPage.PostAsync(client, "nope", Chosen, Chosen, "/");
        Assert.Contains("Неверный текущий", await wrongCurrent.Content.ReadAsStringAsync());

        using var changed = await ChangePasswordPage.PostAsync(client, Initial, Chosen, Chosen, "/connect/authorize?x=1");
        Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        Assert.Equal("/connect/authorize?x=1", changed.Headers.Location!.ToString());

        using var authorize = await client.GetAsync(AuthorizeUrl);
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        Assert.StartsWith(AuthFixture.ClientRedirectUri, authorize.Headers.Location!.ToString());
        Assert.True(QueryHelpers.ParseQuery(authorize.Headers.Location.Query).ContainsKey("code"));

        await using var scope = auth.CreateScope();
        var reloaded = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(account.Id.ToString());
        Assert.False(reloaded!.MustChangePassword);

        // Новый пароль работает, старый — нет.
        using var fresh = auth.CreateClient();
        using var oldLogin = await LoginPage.PostAsync(fresh, "must-change", Initial);
        Assert.Contains("Неверный логин или пароль", await oldLogin.Content.ReadAsStringAsync());
        using var newLogin = await LoginPage.PostAsync(fresh, "must-change", Chosen, "/");
        Assert.Equal(HttpStatusCode.Redirect, newLogin.StatusCode);
        Assert.Equal("/", newLogin.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Owner_Reset_Should_Require_Change_And_Self_Change_Should_Clear_Flag()
    {
        var account = await auth.CreateAccountAsync("reset-flag");
        await using var scope = auth.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<IAccountService>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        // Сброс без текущего пароля (Owner) — ставит MustChangePassword.
        Assert.True((await accounts.ChangePasswordAsync(account.Id, null, Initial, CancellationToken.None)).IsSuccess);
        Assert.True((await users.FindByIdAsync(account.Id.ToString()))!.MustChangePassword);

        // Смена со своим текущим — снимает флаг.
        Assert.True((await accounts.ChangePasswordAsync(account.Id, Initial, Chosen, CancellationToken.None)).IsSuccess);
        Assert.False((await users.FindByIdAsync(account.Id.ToString()))!.MustChangePassword);
    }

    [Fact]
    public async Task Skip_Allows_Ui_And_OAuth_Only_Until_Next_Login()
    {
        var account = await auth.CreateAccountAsync("skip-once", Initial, mustChangePassword: true);
        using var client = auth.CreateClient();
        using var login = await LoginPage.PostAsync(client, account.UserName!, Initial, "/");
        Assert.Equal(ChangePasswordPage.Path, ChangePasswordPage.PathOf(login.Headers.Location!));

        using var page = await client.GetAsync(ChangePasswordPage.Path);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("Напомнить позже", html);
        Assert.DoesNotContain("handler=Keep", html);
        using var blocked = await client.GetAsync("/boards");
        Assert.Equal(ChangePasswordPage.Path, ChangePasswordPage.PathOf(blocked.Headers.Location!));

        using var deferred = await ChangePasswordPage.PostActionAsync(client, "Skip", AuthorizeUrl);
        Assert.Equal(HttpStatusCode.Redirect, deferred.StatusCode);
        Assert.Equal(AuthorizeUrl, deferred.Headers.Location!.ToString());
        using var ui = await client.GetAsync("/boards");
        Assert.Equal(HttpStatusCode.OK, ui.StatusCode);
        using var authorize = await client.GetAsync(AuthorizeUrl);
        Assert.StartsWith(AuthFixture.ClientRedirectUri, authorize.Headers.Location!.ToString());
        Assert.True(QueryHelpers.ParseQuery(authorize.Headers.Location.Query).ContainsKey("code"));

        await using var scope = auth.CreateScope();
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(account.Id.ToString());
        Assert.True(user!.MustChangePassword);
        Assert.Null(user.PasswordRiskAcceptedAt);

        using var logout = await client.PostAsync("/account/logout", null);
        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        using var again = await LoginPage.PostAsync(client, account.UserName!, Initial, "/");
        Assert.Equal(ChangePasswordPage.Path, ChangePasswordPage.PathOf(again.Headers.Location!));
        using var blockedAgain = await client.GetAsync(AuthorizeUrl);
        Assert.Equal(ChangePasswordPage.Path, ChangePasswordPage.PathOf(blockedAgain.Headers.Location!));
        using var changed = await ChangePasswordPage.PostAsync(client, Initial, Chosen, Chosen, "/");
        Assert.Equal("/", changed.Headers.Location!.ToString());
        using var after = auth.CreateClient();
        using var final = await LoginPage.PostAsync(after, account.UserName!, Chosen, "/");
        Assert.Equal("/", final.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Skip_Is_Scoped_To_One_Cookie_And_Rejects_External_ReturnUrl()
    {
        var account = await auth.CreateAccountAsync("skip-other", Initial, mustChangePassword: true);
        using var client = auth.CreateClient();
        using var otherClient = auth.CreateClient();
        using var login = await LoginPage.PostAsync(client, account.UserName!, Initial);
        using var otherLogin = await LoginPage.PostAsync(otherClient, account.UserName!, Initial);
        using var deferred = await ChangePasswordPage.PostActionAsync(client, "Skip", "https://example.net/");
        Assert.Equal("/", deferred.Headers.Location!.ToString());
        using var otherUi = await otherClient.GetAsync("/boards");
        Assert.Equal(ChangePasswordPage.Path, ChangePasswordPage.PathOf(otherUi.Headers.Location!));

        using var otherAuthorize = await otherClient.GetAsync(AuthorizeUrl);
        Assert.Equal(ChangePasswordPage.Path, ChangePasswordPage.PathOf(otherAuthorize.Headers.Location!));
    }

    [Fact]
    public async Task Password_Reset_Should_Forget_Accepted_Risk()
    {
        var account = await auth.CreateAccountAsync("keep-then-reset");
        await using var scope = auth.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<IAccountService>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        var user = (await users.FindByIdAsync(account.Id.ToString()))!;
        user.PasswordRiskAcceptedAt = DateTimeOffset.UtcNow;
        await users.UpdateAsync(user);

        Assert.True((await accounts.ChangePasswordAsync(account.Id, null, Initial, CancellationToken.None)).IsSuccess);

        var reset = (await users.FindByIdAsync(account.Id.ToString()))!;
        Assert.True(reset.MustChangePassword);
        Assert.Null(reset.PasswordRiskAcceptedAt);
    }

    [Fact]
    public async Task Bootstrap_Seeder_Should_Require_New_Password_Even_After_Previous_Acceptance()
    {
        await using var scope = auth.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var seeder = scope.ServiceProvider.GetRequiredService<BootstrapUserSeeder>();
        var admin = (await users.FindByNameAsync("admin"))!;

        try
        {
            admin.MustChangePassword = false;
            admin.PasswordRiskAcceptedAt = DateTimeOffset.UtcNow;
            await users.UpdateAsync(admin);

            await seeder.SeedAsync(CancellationToken.None);
            Assert.True((await users.FindByNameAsync("admin"))!.MustChangePassword);

            admin.MustChangePassword = false;
            admin.PasswordRiskAcceptedAt = null;
            await users.UpdateAsync(admin);
            await seeder.SeedAsync(CancellationToken.None);
            Assert.True((await users.FindByNameAsync("admin"))!.MustChangePassword);
        }
        finally
        {
            // Общая фикстура: вернуть базового пользователя в исходное состояние для остальных тестов.
            admin.MustChangePassword = true;
            admin.PasswordRiskAcceptedAt = null;
            await users.UpdateAsync(admin);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Production_Seeder_Rotates_Only_The_Legacy_Default_Even_When_Already_Flagged(bool legacy, bool flagged)
    {
        const string replacement = "strong-configured-test-secret";
        const string chosen = "independent user password";
        var account = await auth.CreateAccountAsync($"rotate-{legacy}-{flagged}".ToLowerInvariant(), chosen);
        await using var scope = auth.CreateScope();
        var provider = scope.ServiceProvider;
        var users = provider.GetRequiredService<UserManager<ApplicationUser>>();
        var hasher = provider.GetRequiredService<IPasswordHasher<ApplicationUser>>();
        var user = (await users.FindByIdAsync(account.Id.ToString()))!;
        user.MustChangePassword = flagged;
        if (legacy)
        {
            user.PasswordHash = hasher.HashPassword(user, "admin");
            user.PasswordRiskAcceptedAt = DateTimeOffset.UtcNow;
        }
        Assert.True((await users.UpdateAsync(user)).Succeeded);
        var originalStamp = user.SecurityStamp;
        var options = Microsoft.Extensions.Options.Options.Create(
            new Flow.Auth.Options.BootstrapOptions { Id = user.Id, Password = replacement });
        var environment = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            { EnvironmentName = Environments.Production, DisableDefaults = true }).Environment;
        var seeder = new BootstrapUserSeeder(users, hasher, options, environment, provider.GetRequiredService<ILogger<BootstrapUserSeeder>>());

        Assert.False(await seeder.SeedAsync(CancellationToken.None));
        await using var verify = auth.CreateScope();
        var fresh = verify.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var saved = (await fresh.FindByIdAsync(user.Id.ToString()))!;
        Assert.False(await fresh.CheckPasswordAsync(saved, "admin"));
        Assert.True(await fresh.CheckPasswordAsync(saved, legacy ? replacement : chosen));
        Assert.Equal(legacy || flagged, saved.MustChangePassword);
        Assert.Equal(legacy, originalStamp != saved.SecurityStamp);
        Assert.Null(saved.PasswordRiskAcceptedAt);
        var stamp = user.SecurityStamp;
        Assert.False(await seeder.SeedAsync(CancellationToken.None));
        Assert.Equal(stamp, user.SecurityStamp);
    }

    [Fact]
    public async Task ChangePassword_Page_Without_Cookie_Should_Redirect_To_Login()
    {
        using var client = auth.CreateClient();

        using var response = await client.GetAsync(ChangePasswordPage.Path);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/account/login", response.Headers.Location!.AbsolutePath);
    }
}
