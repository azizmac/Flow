using System.Text;
using Flow.Auth.Contracts;
using Flow.Auth.Data;
using Flow.Auth.Options;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Flow.Auth.Security;

public sealed class EmailInvitations(
    UserManager<ApplicationUser> users,
    IOptions<SmtpOptions> smtp,
    IOptions<AuthOptions> auth,
    IInvitationMailer mailer,
    IMemoryCache cache,
    ILogger<EmailInvitations> logger)
{
    private static readonly Lock CooldownLock = new();
    public bool Enabled => smtp.Value.Enabled;

    public async Task<InvitationDelivery> SendAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!Enabled) return InvitationDelivery.Disabled;

        try
        {
            var user = await users.FindByIdAsync(id.ToString());
            if (user?.Email is null || !user.RequiresEmailConfirmation || user.EmailConfirmed || LockoutPolicy.IsDisabled(user))
                return InvitationDelivery.Failed;

            var key = (typeof(EmailInvitations), id);
            lock (CooldownLock)
            {
                if (cache.TryGetValue(key, out _)) return InvitationDelivery.Cooldown;
                cache.Set(key, true, TimeSpan.FromMinutes(1));
            }

            // Фрагмент ссылки не отправляется в запросе GET и не попадает в журналы прокси.
            var token = await users.GenerateEmailConfirmationTokenAsync(user);
            var code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
            var link = $"{auth.Value.Issuer.TrimEnd('/')}/account/confirm-email?userId={id}#{code}";
            var body = $"""
                Вас пригласили в Flow. Ваш логин {user.UserName}.

                Чтобы подтвердить почту, откройте ссылку и нажмите «Подтвердить почту».
                {link}

                Ссылка действует 24 часа. Пароль для первого входа передаст тот, кто вас пригласил.
                Если вы не ждали приглашения, проигнорируйте письмо.
                """;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await mailer.SendAsync(user.Email, "Вас пригласили в Flow", body, timeout.Token);
            return InvitationDelivery.Sent;
        }
        catch (Exception exception)
        {
            // Учетная запись и профиль уже сохранены. SMTP может вернуть адрес и текст письма в ошибке.
            logger.LogWarning("Invitation for user {UserId} failed ({FailureType})", id, exception.GetType().Name);
            return InvitationDelivery.Failed;
        }
    }

    public async Task<bool> ConfirmAsync(Guid userId, string code)
    {
        if (userId == Guid.Empty || code.Length is 0 or > 2048) return false;
        string token;
        try
        {
            token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(code));
        }
        catch (FormatException)
        {
            return false;
        }

        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null || !user.RequiresEmailConfirmation || user.EmailConfirmed || LockoutPolicy.IsDisabled(user)) return false;
        // Identity проверяет срок, назначение, пользователя и security stamp. ConcurrencyStamp
        // позволяет сохранить подтверждение только одному из двух параллельных POST.
        return (await users.ConfirmEmailAsync(user, token)).Succeeded;
    }
}
