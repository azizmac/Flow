using System.Net;
using System.Net.Mail;
using System.Text;
using Flow.Auth.Options;
using Microsoft.Extensions.Options;

namespace Flow.Auth.Security;

public interface IInvitationMailer
{
    Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken);
}

internal sealed class SmtpInvitationMailer(IOptions<SmtpOptions> options) : IInvitationMailer
{
    public async Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken)
    {
        var smtp = options.Value;
        using var client = new SmtpClient(smtp.Host, smtp.Port) { EnableSsl = true };
        if (!string.IsNullOrWhiteSpace(smtp.Username))
            client.Credentials = new NetworkCredential(smtp.Username, smtp.Password);

        using var message = new MailMessage(new MailAddress(smtp.From), new MailAddress(recipient))
        {
            Subject = subject,
            SubjectEncoding = Encoding.UTF8,
            Body = body,
            BodyEncoding = Encoding.UTF8
        };
        await client.SendMailAsync(message, cancellationToken);
    }
}
