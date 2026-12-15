using System.Security.Cryptography;
using Flow.Application.Features.Ai;
using Microsoft.AspNetCore.DataProtection;

namespace Flow.Api.Controllers.Ai;

internal sealed class AiDraftProtector(IDataProtectionProvider provider) : IAiDraftProtector
{
    private readonly ITimeLimitedDataProtector _protector =
        provider.CreateProtector("Flow.Ai.SpecDraft.v1").ToTimeLimitedDataProtector();

    public string Protect(string draft) => _protector.Protect(draft, TimeSpan.FromHours(12));

    public string Unprotect(string token)
    {
        try { return _protector.Unprotect(token); }
        catch (CryptographicException)
        {
            throw new ArgumentException("Срок действия черновика истёк или черновик повреждён.");
        }
    }
}
