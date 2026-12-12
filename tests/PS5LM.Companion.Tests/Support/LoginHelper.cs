using System.Text.RegularExpressions;

namespace PS5LM.Companion.Tests.Support;

internal static partial class LoginHelper
{
    /// <summary>Loads the login page like a browser (antiforgery cookie and hidden field) and posts the form.</summary>
    public static async Task<HttpResponseMessage> SignInAsync(HttpClient client, string token)
    {
        var page = await client.GetStringAsync("/login");
        var match = HiddenField().Match(page);
        Assert.True(match.Success, "The login form carries no antiforgery field.");
        return await client.PostAsync("/login", new FormUrlEncodedContent(
        [
            new(match.Groups["name"].Value, System.Net.WebUtility.HtmlDecode(match.Groups["value"].Value)),
            new("token", token),
        ]));
    }

    [GeneratedRegex("""<input type="hidden" name="(?<name>[^"]+)" value="(?<value>[^"]*)">""")]
    private static partial Regex HiddenField();
}
