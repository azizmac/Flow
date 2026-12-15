using System.Security.Claims;
using Flow.Auth.Data;
using Flow.Auth.Options;
using Microsoft.Extensions.Options;

namespace Flow.Auth.Security;

/// <summary>Отсрочка принадлежит сессии. Для базового владельца она недопустима даже при отключённом сидере.</summary>
public sealed class PasswordChangePolicy(IOptions<BootstrapOptions> bootstrap)
{
    public bool CanDefer(ApplicationUser user) => user.MustChangePassword && user.Id != bootstrap.Value.Id;

    // У старых установок владелец мог оставить исходный пароль, навсегда сняв флаг.
    public bool RequiresOwnerChange(ApplicationUser user) =>
        user.Id == bootstrap.Value.Id && (user.MustChangePassword || user.PasswordRiskAcceptedAt is not null);

    public bool RequiresChange(ApplicationUser user, ClaimsPrincipal principal) =>
        RequiresOwnerChange(user) ||
        (user.MustChangePassword && !principal.HasClaim(AuthConstants.PasswordChangeDeferred, "1"));
}
