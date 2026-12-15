using System.Text.Encodings.Web;
using System.Text.Unicode;
using Flow.Auth.Contracts;
using Flow.Auth.Data;
using Flow.Auth.Options;
using Flow.Auth.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.WebEncoders;
using OpenIddict.Validation.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Flow.Auth.DependencyInjection;

public static class FlowAuthServiceCollectionExtensions
{
    /// <summary>
    /// Регистрирует Auth-модуль: Identity + BCrypt, cookie-схему, OpenIddict server и локальную validation,
    /// AuthDbContext на строке подключения "Postgres" (схема auth), публичный контракт IAccountService,
    /// сидеры, DataProtection и кодировщик Razor. Использование в Flow.Api/Program.cs.
    /// </summary>
    public static IServiceCollection AddAuthModule(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var authSection = configuration.GetSection(AuthOptions.SectionName);
        var auth = authSection.Get<AuthOptions>() ?? new AuthOptions();
        services.Configure<AuthOptions>(authSection);
        services.Configure<BootstrapOptions>(configuration.GetSection(BootstrapOptions.SectionName));
        services.AddSingleton<PasswordChangePolicy>();
        services.AddOptions<SmtpOptions>()
            .Bind(configuration.GetSection(SmtpOptions.SectionName))
            .Validate(options => options.IsValid(auth.Issuer, environment.IsDevelopment()),
                "Check Smtp:Host, Port, From, Username/Password and HTTPS Auth:Issuer.")
            .ValidateOnStart();
        services.AddMemoryCache();
        services.AddScoped<EmailInvitations>();
        services.AddSingleton<IInvitationMailer, SmtpInvitationMailer>();

        // ---- БД: Identity + OpenIddict в схеме auth общей базы flow ----
        var connectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Connection string \"Postgres\" is not configured.");

        services.AddDbContext<AuthDbContext>(options =>
        {
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "auth"));
            options.UseOpenIddict();
        });

        // ---- Identity: хранилище учётных записей. Роли Identity не используются (роль workspace живёт в Flow.Api). ----
        services
            .AddIdentityCore<ApplicationUser>(options =>
            {
                // Длина важнее «спецсимволов»; формат username (^[a-z0-9][a-z0-9._-]{0,30}[a-z0-9]$) проверяет Flow.Api до вызова.
                options.Password.RequiredLength = 8;
                options.Password.RequireDigit = false;
                options.Password.RequireLowercase = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireNonAlphanumeric = false;

                options.User.RequireUniqueEmail = true;
                options.User.AllowedUserNameCharacters = "abcdefghijklmnopqrstuvwxyz0123456789._-";

                // Защита от перебора вместо отдельного rate limiter.
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
            })
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<AuthDbContext>()
            .AddSignInManager()
            .AddDefaultTokenProviders();

        // После AddIdentityCore — иначе Identity вернёт свой PBKDF2-хешер.
        services.AddScoped<IPasswordHasher<ApplicationUser>, BCryptPasswordHasher>();
        services.AddHttpContextAccessor();

        // Схема по умолчанию — диспетчер, а не Bearer напрямую. Раньше cookie жила только между
        // /account/login и /connect/authorize, теперь на ней держится вся сессия серверных страниц.
        //
        // Почему диспетчер, а не мультисхемная политика: при нескольких схемах в одной политике
        // challenge уходит во все сразу, и Bearer (401 + WWW-Authenticate) дерётся с cookie (302 на
        // /account/login) за код ответа. ForwardDefaultSelector решает это однозначно: запрос с
        // Bearer обслуживается ровно как раньше, запрос из браузера без него — по cookie и с
        // человеческим редиректом на вход.
        //
        // CSRF: под /api cookie не принимается вообще — там только Bearer, поэтому подделать запрос
        // к API чужой страницей нельзя в принципе. Для самих страниц защитой остаётся SameSite=Lax
        // (значение по умолчанию, проставлено явно, чтобы его не потеряли при правках) и UseAntiforgery.
        services
            .AddAuthentication(options =>
            {
                options.DefaultScheme = AuthConstants.SmartScheme;
                options.DefaultAuthenticateScheme = AuthConstants.SmartScheme;
                options.DefaultChallengeScheme = AuthConstants.SmartScheme;
            })
            .AddPolicyScheme(AuthConstants.SmartScheme, AuthConstants.SmartScheme, options =>
            {
                options.ForwardDefaultSelector = context =>
                {
                    // Запрос к JSON-API — всегда Bearer, даже без заголовка: так неаутентифицированный
                    // вызов получает честный 401 с WWW-Authenticate, а не 302 на страницу входа,
                    // которую клиенту API некуда показать.
                    if (context.Request.Path.StartsWithSegments(AuthConstants.ApiPathPrefix))
                        return OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;

                    // MCP — тоже только Bearer, но через схему MCP: токен проверяет та же OpenIddict Validation
                    // (ForwardAuthenticate), а 401 несёт resource_metadata для OAuth-discovery клиента MCP.
                    if (context.Request.Path.StartsWithSegments(AuthConstants.McpPathPrefix))
                        return AuthConstants.McpScheme;

                    return context.Request.Headers.Authorization.Any(
                        value => value is not null && value.StartsWith("Bearer ", StringComparison.Ordinal))
                        ? OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme
                        : IdentityConstants.ApplicationScheme;
                };
            })
            .AddCookie(IdentityConstants.ApplicationScheme, options =>
            {
                options.Cookie.Name = "flow.auth";
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.LoginPath = "/account/login";
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
                options.SlidingExpiration = true;
                // Деактивация и смена пароля обновляют SecurityStamp — без этой сверки он никем
                // не проверялся, и cookie деактивированного доживала свои 8 часов. См. CookieSessionValidator.
                options.Events.OnValidatePrincipal = CookieSessionValidator.ValidateAsync;
            });

        // ---- OpenIddict ----
        services.AddOpenIddict()
            .AddCore(options => options.UseEntityFrameworkCore().UseDbContext<AuthDbContext>())
            .AddServer(options =>
            {
                options.SetIssuer(new Uri(auth.Issuer, UriKind.Absolute));

                // Второй адрес discovery — RFC 8414: клиенты MCP ищут метаданные сервера авторизации сначала там,
                // и без него получили бы не 404, а 302 на страницу входа (FallbackPolicy закрывает всё подряд).
                options.SetConfigurationEndpointUris(".well-known/openid-configuration", ".well-known/oauth-authorization-server");

                options.SetAuthorizationEndpointUris("connect/authorize")
                    .SetTokenEndpointUris("connect/token")
                    .SetEndSessionEndpointUris("connect/endsession")
                    .SetUserInfoEndpointUris("connect/userinfo");

                // client_credentials сейчас не используется ни одним клиентом; grant оставлен под машинных
                // клиентов (система-робот) — для них позже будет зарегистрирован отдельный confidential-клиент.
                options.AllowAuthorizationCodeFlow().RequireProofKeyForCodeExchange()
                    .AllowRefreshTokenFlow()
                    .AllowClientCredentialsFlow();

                options.RegisterScopes(Scopes.Email, Scopes.Profile, Scopes.OfflineAccess, AuthConstants.ApiScope);

                // Клиенты MCP по спецификации шлют resource (RFC 8707) — адрес самого MCP-сервера. OpenIddict 7
                // отклоняет незарегистрированные ресурсы, поэтому он объявлен явно и разрешён клиенту flow-mcp.
                options.RegisterResources(AuthConstants.McpResource(auth.Issuer));

                // Access token — подписанный JWT без шифрования; локальная Validation использует ключи server напрямую.
                options.DisableAccessTokenEncryption();
                options.SetAccessTokenLifetime(TimeSpan.FromMinutes(auth.AccessTokenLifetimeMinutes));
                options.SetRefreshTokenLifetime(TimeSpan.FromDays(auth.RefreshTokenLifetimeDays));

                ConfigureKeys(options, auth, environment);

                var aspnet = options.UseAspNetCore()
                    .EnableAuthorizationEndpointPassthrough()
                    .EnableTokenEndpointPassthrough()
                    .EnableEndSessionEndpointPassthrough();

                // Локальный Docker ходит по http; за TLS-терминатором флаг должен быть выключен.
                if (environment.IsDevelopment() || auth.AllowInsecureHttp)
                    aspnet.DisableTransportSecurityRequirement();
            })
            .AddValidation(options =>
            {
                // Server и resource server живут в одном процессе: ключи и issuer берутся напрямую
                // из OpenIddict server, без HTTP-запроса к discovery/JWKS собственного приложения.
                options.UseLocalServer();
                options.UseAspNetCore();
                options.AddAudiences(AuthConstants.ApiResource);
            });

        services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthConstants.CookiePolicy, policy => policy
                .AddAuthenticationSchemes(IdentityConstants.ApplicationScheme)
                .RequireAuthenticatedUser());
        });

        // Публичный контракт модуля для ядра: учётные записи управляются in-process поверх Identity.
        services.AddScoped<IAccountService, AuthAccountManager>();

        // Cookie, antiforgery и TempData подписываются ключами Data Protection: в контейнере их надо пережить рестарт.
        var keysPath = configuration["DataProtection:KeysPath"];
        if (!string.IsNullOrWhiteSpace(keysPath))
            services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keysPath));

        services.AddScoped<ClientSeeder>();
        services.AddScoped<BootstrapUserSeeder>();
        services.AddHostedService<AuthDatabaseInitializer>();

        // По умолчанию Razor кодирует всё вне Basic Latin в &#x...; — русские тексты страницы входа отдаём как есть.
        services.Configure<WebEncoderOptions>(options =>
            options.TextEncoderSettings = new TextEncoderSettings(UnicodeRanges.All));

        return services;
    }

    private static void ConfigureKeys(OpenIddictServerBuilder options, AuthOptions auth, IHostEnvironment environment)
    {
        using var loggerFactory = LoggerFactory.Create(b => b.AddConsole());
        var logger = loggerFactory.CreateLogger("Flow.Auth.Certificates");

        if (auth.UseEphemeralKeys)
        {
            options.AddEphemeralEncryptionKey().AddEphemeralSigningKey();
            return;
        }

        if (environment.IsDevelopment())
        {
            options.AddDevelopmentEncryptionCertificate().AddDevelopmentSigningCertificate();
            return;
        }

        // Нет файла — создаётся самоподписанный (Docker: volume auth-certs). Настоящие сертификаты кладутся по тем же путям.
        options.AddSigningCertificate(SelfSignedCertificates.LoadOrCreate(auth.SigningCertificate, "Auth:SigningCertificate", "Flow.Auth signing", logger));
        options.AddEncryptionCertificate(SelfSignedCertificates.LoadOrCreate(auth.EncryptionCertificate, "Auth:EncryptionCertificate", "Flow.Auth encryption", logger));
    }
}
