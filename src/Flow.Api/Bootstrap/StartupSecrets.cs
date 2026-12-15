using AuthBootstrap = Flow.Auth.Options.BootstrapOptions;
using Flow.Infrastructure.OpenCode;

namespace Flow.Api.Bootstrap;

public static class StartupSecrets
{
    public static void Validate(IConfiguration configuration)
    {
        var bootstrap = configuration.GetSection(AuthBootstrap.SectionName).Get<AuthBootstrap>() ?? new();
        var openCode = configuration.GetSection(OpenCodeOptions.SectionName).Get<OpenCodeOptions>() ?? new();
        if (bootstrap.Enabled)
            ValidateSecret(bootstrap.Password, "Bootstrap:Password");
        if (!openCode.Enabled) return;
        ValidateSecret(openCode.Password, "OpenCode:Password");
        if (bootstrap.Enabled && bootstrap.Password.Trim() == openCode.Password.Trim())
            throw new InvalidOperationException("Bootstrap:Password и OpenCode:Password должны отличаться.");
    }

    private static void ValidateSecret(string? password, string setting)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Trim().Length < 16 ||
            password.Trim() is "flow-opencode-local" or "admin")
            throw new InvalidOperationException($"Задайте уникальный секрет {setting} длиной от 16 символов.");
    }
}
