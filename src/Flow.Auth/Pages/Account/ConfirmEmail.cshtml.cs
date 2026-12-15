using Flow.Auth.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Flow.Auth.Pages.Account;

[AllowAnonymous]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ConfirmEmailModel(EmailInvitations invitations) : PageModel
{
    public Guid UserId { get; private set; }
    public bool? Confirmed { get; private set; }

    public void OnGet(Guid userId) => UserId = userId;

    public async Task OnPostAsync([FromForm] Guid userId, [FromForm] string? code) =>
        Confirmed = ModelState.IsValid && code is not null && await invitations.ConfirmAsync(userId, code);
}
