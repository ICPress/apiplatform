using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Platform.Instruments;

// A short-lived, authenticated assertion issued only by the website. No raw IP
// or bearer token is passed to the browser or written into the guest quota table.
public sealed record GuestAccessTicket(string Key, bool IsCrawler, DateTime Month)
{
    public const string HeaderName = "X-ICPress-Guest-Access";
    public static bool Configured(string secret) => Encoding.UTF8.GetByteCount(secret ?? "") >= 32;
    public static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
    public static DateTime MonthStart(DateTime utc) => new(utc.Year, utc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
    private static string Mac(string secret, string value) => Convert.ToHexString(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(value)));
    public static string Issue(string secret, IPAddress ip, bool crawler, DateTimeOffset now)
    {
        if (!Configured(secret)) throw new InvalidOperationException("Guest access secret is not configured.");
        var month = now.UtcDateTime.ToString("yyyyMM", CultureInfo.InvariantCulture);
        var key = Mac(secret, "guest-ip-v1|" + month + "|" + Convert.ToHexString(Normalize(ip).GetAddressBytes()));
        var payload = $"{(crawler ? "crawler" : "guest")}.{key}.{month}.{now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}";
        return payload + "." + Mac(secret, "guest-ticket-v1|" + payload);
    }
    public static GuestAccessTicket? Verify(string secret, string? value, DateTimeOffset now)
    {
        if (!Configured(secret) || string.IsNullOrEmpty(value) || value.Length > 200) return null;
        var parts = value.Split('.');
        if (parts.Length != 5 || parts[0] is not ("guest" or "crawler") || parts[1].Length != 64 || parts[4].Length != 64 ||
            !parts[1].All(Uri.IsHexDigit) || !parts[4].All(Uri.IsHexDigit) ||
            parts[2] != now.UtcDateTime.ToString("yyyyMM", CultureInfo.InvariantCulture) ||
            !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var stamp) ||
            stamp < now.ToUnixTimeSeconds() - 120 || stamp > now.ToUnixTimeSeconds() + 10) return null;
        var payload = string.Join('.', parts.Take(4));
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(parts[4]),
            Convert.FromHexString(Mac(secret, "guest-ticket-v1|" + payload)))) return null;
        return new(parts[1], parts[0] == "crawler", MonthStart(now.UtcDateTime));
    }
}
