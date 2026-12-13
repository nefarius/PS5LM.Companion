using System.Security.Cryptography;

using Microsoft.Extensions.Options;

using PS5LM.Companion.App.Inference;

namespace PS5LM.Companion.App.Security;

/// <summary>
/// Shared-secret gate for the dashboard and the REST API. The token is accepted as a bearer token or <c>x-api-key</c>
/// (automation) or as the protected session cookie set by the login form (browsers). <c>/health</c> stays open for container probes.
/// </summary>
internal sealed class AccessTokenMiddleware(RequestDelegate next, IOptions<CompanionOptions> options, SessionCookies sessions)
{
    public const string CookieName = "ps5lm_token";
    public const string LoginPath = "/login";
    public const string LogoutPath = "/logout";

    private readonly byte[]? _tokenHash = string.IsNullOrWhiteSpace(options.Value.AccessToken)
        ? null
        : SessionCookies.Hash(options.Value.AccessToken);

    public async Task InvokeAsync(HttpContext context)
    {
        if (_tokenHash is null || IsOpen(context.Request.Path) || IsAuthorized(context.Request))
        {
            await next(context);
            return;
        }

        if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.StartsWithSegments("/_blazor", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (context.Request.Path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase))
        {
            // The inference gateway is called by SDKs, which parse the body and never follow a login redirect.
            await InferenceGateway.WriteError(context, StatusCodes.Status401Unauthorized, "authentication_error", "Invalid or missing access token.", "invalid_api_key");
            return;
        }

        context.Response.Redirect(LoginPath);
    }

    /// <summary>Checks a candidate in constant time.</summary>
    public static bool Matches(string? candidate, string expected) =>
        candidate is not null
        && CryptographicOperations.FixedTimeEquals(SessionCookies.Hash(candidate), SessionCookies.Hash(expected));

    private static bool IsOpen(PathString path) =>
        path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments(LoginPath, StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments(LogoutPath, StringComparison.OrdinalIgnoreCase);

    private bool Matches(string? candidate) =>
        !string.IsNullOrEmpty(candidate)
        && CryptographicOperations.FixedTimeEquals(SessionCookies.Hash(candidate), _tokenHash!);

    private bool IsAuthorized(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            && Matches(header["Bearer ".Length..].Trim()))
        {
            return true;
        }

        // Anthropic SDKs send the key this way.
        if (request.Headers.TryGetValue("x-api-key", out var apiKey) && Matches(apiKey.ToString().Trim()))
        {
            return true;
        }

        return request.Cookies.TryGetValue(CookieName, out var cookie) && sessions.IsValid(cookie, _tokenHash!);
    }
}
