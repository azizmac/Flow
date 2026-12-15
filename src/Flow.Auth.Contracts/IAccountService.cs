namespace Flow.Auth.Contracts;

/// <summary>
/// Публичный контракт Auth-модуля: учётные записи (username, email, пароль, блокировка входа).
/// Ядро вызывает этот интерфейс, реализация — Flow.Auth (Security/AuthAccountManager, in-process поверх Identity).
/// Auth-модуль — источник истины для username/email: команды сначала меняют учётную запись,
/// и только при успехе — копию в Users.
/// </summary>
public interface IAccountService
{
    /// <summary>Id задаёт вызывающий: учётная запись и профиль User должны совпадать по ключу.</summary>
    Task<AccountResult> CreateAsync(Guid id, string username, string email, string password, CancellationToken cancellationToken);

    /// <summary>Вызывать после сохранения профиля. Сбой почты не отменяет создание учётной записи.</summary>
    Task<InvitationDelivery> SendInvitationAsync(Guid id, CancellationToken cancellationToken);

    Task<AccountResult> ChangeUsernameAsync(Guid id, string username, CancellationToken cancellationToken);

    Task<AccountResult> ChangeEmailAsync(Guid id, string email, CancellationToken cancellationToken);

    /// <summary>currentPassword = null — сброс без проверки текущего (право Owner проверяет Application).</summary>
    Task<AccountResult> ChangePasswordAsync(Guid id, string? currentPassword, string newPassword, CancellationToken cancellationToken);

    /// <summary>Постоянная блокировка входа и refresh-токенов (деактивация).</summary>
    Task DisableAsync(Guid id, CancellationToken cancellationToken);

    Task EnableAsync(Guid id, CancellationToken cancellationToken);
}

public enum InvitationDelivery { Disabled, Sent, Failed, Cooldown }

public enum AccountResultStatus
{
    Success,
    UsernameTaken,
    EmailTaken,

    /// <summary>Auth-модуль отверг ввод (слабый пароль, неверный текущий пароль, формат, нет учётной записи) — Error содержит текст.</summary>
    Invalid
}

public sealed record AccountResult(AccountResultStatus Status, string? Error = null)
{
    public bool IsSuccess => Status == AccountResultStatus.Success;

    public static AccountResult Success() => new(AccountResultStatus.Success);

    public static AccountResult UsernameTaken(string message) => new(AccountResultStatus.UsernameTaken, message);

    public static AccountResult EmailTaken(string message) => new(AccountResultStatus.EmailTaken, message);

    public static AccountResult Invalid(string message) => new(AccountResultStatus.Invalid, message);
}
