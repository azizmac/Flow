using System.Net.Mail;

namespace Flow.Auth.Options;

public sealed class SmtpOptions
{
    public const string SectionName = "Smtp";
    public bool Enabled { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public string From { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";

    public bool IsValid(string issuer, bool development) =>
        !Enabled ||
        (!string.IsNullOrWhiteSpace(Host) && Port is > 0 and <= 65535 &&
         MailAddress.TryCreate(From, out _) &&
         string.IsNullOrWhiteSpace(Username) == string.IsNullOrEmpty(Password) &&
         Uri.TryCreate(issuer, UriKind.Absolute, out var url) &&
         url.Query.Length == 0 && url.Fragment.Length == 0 && url.UserInfo.Length == 0 &&
         (url.Scheme == Uri.UriSchemeHttps || development && url.IsLoopback && url.Scheme == Uri.UriSchemeHttp));
}
