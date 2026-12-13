using System.Text.RegularExpressions;

namespace PS5LM.Companion.Tests.Support;

internal static partial class LoginHelper
{
    /// <summary>Loads the login page like a browser (antiforgery cookie and hidden field) and posts the form.</summary>
    public static async Task<HttpResponseMessage> SignInAsync(HttpClient client, string token) =>
        await client.PostAsync("/login", new FormUrlEncodedContent(
        [
            await AntiforgeryFieldAsync(client),
            new("token", token),
        ]));

    /// <summary>The hidden antiforgery field of the login form; the client keeps the matching cookie.</summary>
    public static async Task<KeyValuePair<string, string>> AntiforgeryFieldAsync(HttpClient client)
    {
        var page = await client.GetStringAsync("/login");
        var match = HiddenField().Match(page);
        Assert.True(match.Success, "The login form carries no antiforgery field.");
        return new(match.Groups["name"].Value, System.Net.WebUtility.HtmlDecode(match.Groups["value"].Value));
    }

    [GeneratedRegex("""<input type="hidden" name="(?<name>[^"]+)" value="(?<value>[^"]*)">""")]
    private static partial Regex HiddenField();
}
