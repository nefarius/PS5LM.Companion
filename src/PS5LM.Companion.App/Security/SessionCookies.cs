using System.Security.Cryptography;
using System.Text;

using Microsoft.AspNetCore.DataProtection;

namespace PS5LM.Companion.App.Security;

/// <summary>
/// The value of the login cookie: a data-protected, time-limited proof that the holder knew the access token.
/// It carries a hash of the token, never the token, and stops working when the token is changed or the key ring is lost.
/// </summary>
internal sealed class SessionCookies(IDataProtectionProvider provider)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    private readonly ITimeLimitedDataProtector _protector = provider.CreateProtector("PS5LM.Companion.Session").ToTimeLimitedDataProtector();

    public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    public string Issue(byte[] tokenHash) => _protector.Protect(Convert.ToBase64String(tokenHash), Lifetime);

    public bool IsValid(string? cookie, byte[] tokenHash)
    {
        if (string.IsNullOrEmpty(cookie))
        {
            return false;
        }

        try
        {
            var payload = Convert.FromBase64String(_protector.Unprotect(cookie));
            return CryptographicOperations.FixedTimeEquals(payload, tokenHash);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }
    }
}
