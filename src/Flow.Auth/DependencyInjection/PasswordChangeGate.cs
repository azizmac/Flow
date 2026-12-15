using Flow.Auth.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Flow.Auth.DependencyInjection;

public static class PasswordChangeGate
{
    /// <summary>После проверки cookie закрывает прямые переходы в UI и подключение к Blazor до смены пароля.</summary>
    public static IApplicationBuilder UsePasswordChangeGate(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var metadata = context.GetEndpoint()?.Metadata;
            // Вход, выход, статика и discovery публичны. /connect/authorize проверяет условие
            // в контроллере, чтобы при возврате восстановить и POST-параметры запроса OAuth.
            if (!context.Items.ContainsKey(typeof(PasswordChangePolicy)) ||
                metadata?.GetMetadata<IAllowAnonymous>() is not null ||
                metadata?.GetMetadata<PageActionDescriptor>()?.ViewEnginePath == "/Account/ChangePassword")
            {
                await next(context);
                return;
            }

            var request = context.Request;
            if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var returnUrl = request.PathBase + request.Path + request.QueryString;
            context.Response.Redirect(request.PathBase + "/account/change-password" + QueryString.Create("ReturnUrl", returnUrl));
        });
}
