using Microsoft.AspNetCore.Identity;

namespace Flow.Auth.Data;

/// <summary>
/// Учётная запись (Identity). Id совпадает с Flow.Domain.User.Id в Flow.Api — так профиль и учётная запись
/// связаны без дополнительных таблиц. Имя, должность, ссылки и роль workspace здесь намеренно отсутствуют:
/// это профиль, которым владеет Flow.Api.
/// </summary>
public sealed class ApplicationUser : IdentityUser<Guid>
{
    /// <summary>
    /// Пароль задан не самим человеком. Флаг снимает только смена пароля.
    /// Отсрочку для приглашённого пользователя хранит cookie текущей сессии.
    /// </summary>
    public bool MustChangePassword { get; set; }

    /// <summary>Признак аккаунта с обязательным подтверждением почты. Переживает отключение SMTP.</summary>
    public bool RequiresEmailConfirmation { get; set; }

    /// <summary>
    /// След прежнего постоянного отказа от смены пароля. У базового владельца означает, что исходный
    /// пароль так и не был заменён. При смене или сбросе обнуляется.
    /// </summary>
    public DateTimeOffset? PasswordRiskAcceptedAt { get; set; }
}
