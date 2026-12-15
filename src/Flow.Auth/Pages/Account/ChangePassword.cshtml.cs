using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Flow.Auth.Data;
using Flow.Auth.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Flow.Auth.Pages.Account;

/// <summary>
/// Обязательная смена пароля: сюда ведут /account/login и /connect/authorize, пока стоит
/// <see cref="ApplicationUser.MustChangePassword"/>. Требует cookie входа (иначе — на /account/login).
/// После смены — обратно на ReturnUrl (обычно /connect/authorize), и клиент получает токен.
/// Для приглашённых пользователей разрешена отсрочка до следующего входа.
/// </summary>
[Authorize(Policy = AuthConstants.CookiePolicy)]
public sealed class ChangePasswordModel(
    SignInManager<ApplicationUser> signIn,
    UserManager<ApplicationUser> users,
    PasswordChangePolicy passwordPolicy) : PageModel
{
    [BindProperty]
    public InputModel Input { get; set; } = new();

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    public string? Error { get; private set; }

    public bool Forced { get; private set; }

    public bool CanDefer { get; private set; }

    public sealed class InputModel
    {
        [Required]
        [DataType(DataType.Password)]
        public string CurrentPassword { get; set; } = string.Empty;

        [Required]
        [DataType(DataType.Password)]
        public string NewPassword { get; set; } = string.Empty;

        [Required]
        [DataType(DataType.Password)]
        public string ConfirmPassword { get; set; } = string.Empty;
    }

    public async Task<IActionResult> OnGetAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
            return Challenge();

        SetPolicy(user);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
            return Challenge();

        SetPolicy(user);

        if (!ModelState.IsValid)
        {
            Error = "Заполните все поля.";
            return Page();
        }

        if (Input.NewPassword != Input.ConfirmPassword)
        {
            Error = "Пароли не совпадают.";
            return Page();
        }

        if (Input.NewPassword == Input.CurrentPassword)
        {
            Error = "Новый пароль должен отличаться от текущего.";
            return Page();
        }

        var result = await users.ChangePasswordAsync(user, Input.CurrentPassword, Input.NewPassword);
        if (!result.Succeeded)
        {
            Error = Translate(result);
            return Page();
        }

        user.MustChangePassword = false;
        user.PasswordRiskAcceptedAt = null;
        var saved = await users.UpdateAsync(user);
        if (!saved.Succeeded)
        {
            Error = "Не удалось обновить учётную запись. Войдите заново с новым паролем.";
            return Page();
        }
        await signIn.RefreshSignInAsync(user);

        return LocalRedirect(SafeReturnUrl);
    }

    public async Task<IActionResult> OnPostSkipAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
            return Challenge();

        if (!passwordPolicy.CanDefer(user))
            return StatusCode(StatusCodes.Status403Forbidden);

        await signIn.SignInWithClaimsAsync(user, isPersistent: false,
            [new Claim(AuthConstants.PasswordChangeDeferred, "1")]);
        return LocalRedirect(SafeReturnUrl);
    }

    private void SetPolicy(ApplicationUser user)
    {
        Forced = passwordPolicy.RequiresChange(user, User);
        CanDefer = Forced && passwordPolicy.CanDefer(user);
    }

    private string SafeReturnUrl => string.IsNullOrEmpty(ReturnUrl) || !Url.IsLocalUrl(ReturnUrl) ? "/" : ReturnUrl;

    /// <summary>Коды IdentityErrorDescriber → русский текст; неизвестные — как есть.</summary>
    private static string Translate(IdentityResult result) => string.Join(" ", result.Errors.Select(e => e.Code switch
    {
        nameof(IdentityErrorDescriber.PasswordMismatch) => "Неверный текущий пароль.",
        nameof(IdentityErrorDescriber.PasswordTooShort) => "Новый пароль должен быть не короче 8 символов.",
        _ => e.Description
    }));
}
