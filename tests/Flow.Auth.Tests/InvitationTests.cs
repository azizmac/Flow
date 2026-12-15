using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Flow.Application.Features.Users.Commands.UserCreateCommand;
using Flow.Auth.Contracts;
using Flow.Auth.Data;
using Flow.Auth.Options;
using Flow.Auth.Security;
using Flow.Shared.Contracts.Users;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Flow.Auth.Tests;

[Collection(AuthCollection.Name)]
public sealed class InvitationTests(AuthFixture auth)
{
    private const string Password = "test password 123";

    [Fact]
    public async Task Invite_Confirms_Once_Only_By_Post_And_Does_Not_Sign_In()
    {
        var mail = new TestMailer();
        await using var app = WithMail(mail);
        using var client = Client(app);
        var user = await CreateAsync(app, "mail-invited");
        Assert.True(user.InvitationSent);
        Assert.Equal(user.Email, mail.Recipient);
        Assert.Contains(user.Username, mail.Body);
        Assert.DoesNotContain(Password, mail.Body);
        Assert.Equal("http://localhost/account/confirm-email?userId=" + user.Id, mail.Link.GetLeftPart(UriPartial.Query));
        Assert.NotEmpty(mail.Link.Fragment);

        using var pending = await LoginPage.PostAsync(client, user.Username, Password);
        Assert.Equal(HttpStatusCode.OK, pending.StatusCode);
        Assert.Contains("Подтвердите почту", await pending.Content.ReadAsStringAsync());
        Assert.Equal(1, mail.Count);
        using var get = await client.GetAsync(mail.Link.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.False(await IsConfirmedAsync(app, user.Id));
        using var noCsrf = await client.PostAsync(mail.Link.PathAndQuery, new FormUrlEncodedContent(
            new Dictionary<string, string> { ["code"] = mail.Link.Fragment[1..], ["userId"] = user.Id.ToString() }));
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);

        Assert.Contains("Ссылка недействительна", await ConfirmAsync(client, mail.Link, user.Id, "wrong!"));
        Assert.False(await IsConfirmedAsync(app, user.Id));
        Assert.Contains("Почта подтверждена", await ConfirmAsync(client, mail.Link, user.Id));
        Assert.True(await IsConfirmedAsync(app, user.Id));
        Assert.Contains("Ссылка недействительна", await ConfirmAsync(client, mail.Link, user.Id));
        using var anonymous = await client.GetAsync("/boards");
        Assert.Equal("/account/login", ChangePasswordPage.PathOf(anonymous.Headers.Location!));
        using var login = await LoginPage.PostAsync(client, user.Username, Password);
        Assert.Equal(ChangePasswordPage.Path, ChangePasswordPage.PathOf(login.Headers.Location!));
    }

    [Fact]
    public async Task Smtp_Without_StartTls_Receives_No_Credentials_Or_Invitation()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var app = auth.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.PostConfigure<SmtpOptions>(options =>
            {
                options.Enabled = true;
                options.Host = IPAddress.Loopback.ToString();
                options.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                options.From = "flow@example.invalid";
                options.Username = "smtp-test";
                options.Password = "synthetic-password";
            })));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var creation = CreateAsync(app, "mail-no-tls");
        using var client = await listener.AcceptTcpClientAsync(timeout.Token);
        await using var connection = client.GetStream();
        using var reader = new StreamReader(connection);
        await using var writer = new StreamWriter(connection) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 localhost SMTP");
        Assert.StartsWith("EHLO ", await reader.ReadLineAsync(timeout.Token));
        // Сервер предлагает авторизацию, но не умеет шифровать соединение.
        await writer.WriteLineAsync("250-localhost\r\n250 AUTH LOGIN");
        var command = await reader.ReadLineAsync(timeout.Token);
        Assert.True(command is null or "QUIT", "SMTP client attempted to continue without TLS.");
        if (command == "QUIT") await writer.WriteLineAsync("221 Bye");

        var user = await creation;
        Assert.False(user.InvitationSent);
        Assert.False(await IsConfirmedAsync(app, user.Id));
    }

    [Fact]
    public async Task Failed_Mail_Leaves_Profile_And_Account_And_Allows_Resend_On_Valid_Login()
    {
        var mail = new TestMailer { Fail = true };
        await using var app = WithMail(mail);
        var user = await CreateAsync(app, "mail-retry");
        Assert.False(user.InvitationSent);
        Assert.False(await IsConfirmedAsync(app, user.Id));
        Assert.Equal(1, mail.Count);

        // Перезапуск сбрасывает минутную паузу в памяти. БД между хостами одна.
        mail.Fail = false;
        await using var retryHost = WithMail(mail);
        using var retry = Client(retryHost);
        using var invalid = await LoginPage.PostAsync(retry, user.Username, "invalid password");
        Assert.Equal(1, mail.Count);
        using var valid = await LoginPage.PostAsync(retry, user.Username, Password);
        Assert.Equal(2, mail.Count);
        Assert.Contains("новую ссылку", await valid.Content.ReadAsStringAsync());
        Assert.Contains("Почта подтверждена", await ConfirmAsync(retry, mail.Link, user.Id));
    }

    [Fact]
    public async Task Disabling_Mail_Does_Not_Confirm_New_Users_Or_Invalidate_Already_Sent_Links()
    {
        var mail = new TestMailer();
        await using var app = WithMail(mail);
        var user = await CreateAsync(app, "mail-pending");
        using var disabled = auth.CreateClient();
        using var login = await LoginPage.PostAsync(disabled, user.Username, Password);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Contains("Отправка новых писем отключена", await login.Content.ReadAsStringAsync());
        Assert.False(await IsConfirmedAsync(app, user.Id));
        Assert.Contains("Почта подтверждена", await ConfirmAsync(disabled, mail.Link, user.Id));
        using var confirmed = await LoginPage.PostAsync(disabled, user.Username, Password);
        Assert.Equal(HttpStatusCode.Redirect, confirmed.StatusCode);
    }

    [Fact]
    public async Task Changing_Pending_Address_Invalidates_The_Old_Link_And_Preserves_The_Requirement()
    {
        var mail = new TestMailer();
        await using var app = WithMail(mail);
        var user = await CreateAsync(app, "mail-correction");
        var old = mail.Link;
        const string corrected = "corrected@example.com";
        await using (var scope = auth.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<IAccountService>();
            Assert.True((await service.ChangeEmailAsync(user.Id, corrected, CancellationToken.None)).IsSuccess);
        }
        using var disabled = auth.CreateClient();
        Assert.Contains("Ссылка недействительна", await ConfirmAsync(disabled, old, user.Id));
        using var login = await LoginPage.PostAsync(disabled, user.Username, Password);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.False(await IsConfirmedAsync(app, user.Id));
        await using var resend = WithMail(mail);
        using var enabled = Client(resend);
        using var retry = await LoginPage.PostAsync(enabled, user.Username, Password);
        Assert.Equal(corrected, mail.Recipient);
        Assert.Contains("Почта подтверждена", await ConfirmAsync(enabled, mail.Link, user.Id));
    }

    [Fact]
    public async Task Changed_Email_Blocks_Existing_Cookie_And_Refresh_Until_Reconfirmed()
    {
        var mail = new TestMailer();
        await using var app = WithMail(mail);
        using var client = Client(app);
        var user = await CreateAsync(app, "mail-refresh");
        Assert.Contains("Почта подтверждена", await ConfirmAsync(client, mail.Link, user.Id));
        const string ownPassword = "test changed password";
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<IAccountService>();
            Assert.True((await service.ChangePasswordAsync(user.Id, Password, ownPassword, CancellationToken.None)).IsSuccess);
        }
        var tokens = await CodeFlowTests.AuthorizeAsync(client, user.Username, ownPassword);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<IAccountService>();
            Assert.True((await service.ChangeEmailAsync(user.Id, "mail-reconfirm@example.com", CancellationToken.None)).IsSuccess);
        }
        Assert.False(await IsConfirmedAsync(app, user.Id));
        using var page = await client.GetAsync("/boards");
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.Equal("/account/login", ChangePasswordPage.PathOf(page.Headers.Location!));
        var refreshed = await CodeFlowTests.RefreshAsync(client, tokens.GetProperty("refresh_token").GetString()!);
        Assert.Equal(HttpStatusCode.BadRequest, refreshed.Status);
        Assert.Equal("invalid_grant", refreshed.Body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Expired_Or_Other_Account_Token_Is_Rejected_And_Existing_User_Still_Signs_In()
    {
        var existing = await auth.CreateAccountAsync("mail-existing", Password);
        // До поддержки приглашений некоторые импортированные учётные записи могли не иметь отметки.
        await using (var scope = auth.CreateScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var tracked = await manager.FindByIdAsync(existing.Id.ToString());
            Assert.NotNull(tracked);
            tracked.EmailConfirmed = false;
            Assert.True((await manager.UpdateAsync(tracked)).Succeeded);
        }
        var mail = new TestMailer();
        await using var app = WithMail(mail);
        using var client = Client(app);
        var first = await CreateAsync(app, "mail-first");
        var second = await CreateAsync(app, "mail-second");
        Assert.Contains("Ссылка недействительна", await ConfirmAsync(client, mail.Link, first.Id));
        Assert.False(await IsConfirmedAsync(app, first.Id));
        await using var expired = app.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Configure<DataProtectionTokenProviderOptions>(o => o.TokenLifespan = TimeSpan.FromMinutes(-1))));
        using var expiredClient = Client(expired);
        Assert.Contains("Ссылка недействительна", await ConfirmAsync(expiredClient, mail.Link, second.Id));
        Assert.False(await IsConfirmedAsync(expired, second.Id));
        using var login = await LoginPage.PostAsync(client, existing.UserName!, Password);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal(2, mail.Count);
    }

    private WebApplicationFactory<Program> WithMail(TestMailer mail) =>
        auth.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<SmtpOptions>(options =>
            {
                options.Enabled = true;
                options.Host = "smtp.invalid";
                options.From = "flow@example.com";
            });
            services.AddSingleton<IInvitationMailer>(mail);
        }));

    private static HttpClient Client(WebApplicationFactory<Program> app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static async Task<UserResponse> CreateAsync(WebApplicationFactory<Program> app, string username)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new UserCreateCommand(
            AuthFixture.BootstrapId, username, username + "@example.com", "Mail", "Test", Password));
        return Assert.IsType<UserResponse>(result.Response);
    }

    private static async Task<bool> IsConfirmedAsync(WebApplicationFactory<Program> app, Guid id)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await manager.FindByIdAsync(id.ToString());
        Assert.NotNull(user);
        return user.EmailConfirmed;
    }

    private static async Task<string> ConfirmAsync(HttpClient client, Uri link, Guid id, string? code = null)
    {
        var html = await client.GetStringAsync(link.PathAndQuery);
        var csrf = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(csrf);
        using var result = await client.PostAsync(link.AbsolutePath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["userId"] = id.ToString(),
            ["code"] = code ?? link.Fragment[1..],
            ["__RequestVerificationToken"] = csrf
        }));
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        return await result.Content.ReadAsStringAsync();
    }

    private sealed class TestMailer : IInvitationMailer
    {
        public bool Fail { get; set; }
        public int Count { get; private set; }
        public string Recipient { get; private set; } = "";
        public string Body { get; private set; } = "";
        public Uri Link => new(Body.Split('\n').Single(line => line.StartsWith("http://", StringComparison.Ordinal)).Trim());

        public Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken)
        {
            Count++;
            if (Fail) throw new InvalidOperationException("Fake SMTP outage");
            Recipient = recipient;
            Body = body;
            return Task.CompletedTask;
        }
    }
}
