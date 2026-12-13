using System.Net;

using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;

using PS5LM.Companion.App.Components;

namespace PS5LM.Companion.App.Security;

internal static class LoginEndpoints
{
    public static void MapLogin(this IEndpointRouteBuilder app)
    {
        app.MapGet(AccessTokenMiddleware.LoginPath, (HttpContext context, IAntiforgery antiforgery) =>
            Results.Content(Page(error: false, antiforgery.GetAndStoreTokens(context)), "text/html"));

        app.MapPost(AccessTokenMiddleware.LoginPath, async (HttpContext context, IOptions<CompanionOptions> options, IAntiforgery antiforgery, SessionCookies sessions) =>
        {
            if (!context.Request.HasFormContentType)
            {
                return Results.Content("The sign-in form must be posted as a form.", "text/plain", statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                await antiforgery.ValidateRequestAsync(context);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.Content("The sign-in form has expired. Reload the page and try again.", "text/plain", statusCode: StatusCodes.Status400BadRequest);
            }

            var form = await context.Request.ReadFormAsync();
            var expected = options.Value.AccessToken;
            if (string.IsNullOrWhiteSpace(expected) || !AccessTokenMiddleware.Matches(form["token"], expected))
            {
                return Results.Content(Page(error: true, antiforgery.GetAndStoreTokens(context)), "text/html", statusCode: StatusCodes.Status401Unauthorized);
            }

            context.Response.Cookies.Append(
                AccessTokenMiddleware.CookieName,
                sessions.Issue(SessionCookies.Hash(expected)),
                new CookieOptions
                {
                    HttpOnly = true,
                    SameSite = SameSiteMode.Strict,
                    Secure = context.Request.IsHttps,
                    Expires = DateTimeOffset.UtcNow.Add(SessionCookies.Lifetime),
                });
            return Results.Redirect("/");
        });

        app.MapPost(AccessTokenMiddleware.LogoutPath, async (HttpContext context, IAntiforgery antiforgery) =>
        {
            // A cross-site form post must not be able to sign the user out.
            if (!context.Request.HasFormContentType)
            {
                return Results.Content("The sign-out form must be posted as a form.", "text/plain", statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                await antiforgery.ValidateRequestAsync(context);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.Content("The sign-out request is not valid. Reload the page and try again.", "text/plain", statusCode: StatusCodes.Status400BadRequest);
            }

            context.Response.Cookies.Delete(
                AccessTokenMiddleware.CookieName,
                new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = context.Request.IsHttps });
            return Results.Redirect(AccessTokenMiddleware.LoginPath);
        });
    }

    private static string Page(bool error, AntiforgeryTokenSet tokens) => $$"""
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8"><title>{{AppPageTitle.Prefix}}Sign in</title>
        <meta name="viewport" content="width=device-width, initial-scale=1"></head>
        <body style="font-family:sans-serif;max-width:22rem;margin:4rem auto">
        <h1>PS5LM Companion</h1>
        {{(error ? "<p style=\"color:#c00\">Wrong access token.</p>" : string.Empty)}}
        <form method="post" action="{{WebUtility.HtmlEncode(AccessTokenMiddleware.LoginPath)}}">
        <input type="hidden" name="{{WebUtility.HtmlEncode(tokens.FormFieldName)}}" value="{{WebUtility.HtmlEncode(tokens.RequestToken)}}">
        <input type="password" name="token" placeholder="Access token" autofocus style="width:100%;padding:.5rem">
        <button type="submit" style="margin-top:.5rem;padding:.5rem 1rem">Sign in</button>
        </form></body></html>
        """;
}
