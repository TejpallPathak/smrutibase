using System.Globalization;

namespace SmrutiBase;

internal static class Ids
{
    private const string Lower = "abcdefghijklmnopqrstuvwxyz0123456789";
    private const string Mixed = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    /// <summary>15 random [a-z0-9] characters, like PocketBase record ids.</summary>
    public static string NewId(int length = 15) => Crypto.RandomString(Lower, length);

    public static string NewSecret(int length = 50) => Crypto.RandomString(Mixed, length);

    public static string Now() => Format(DateTime.UtcNow);

    public static string Format(DateTime utc) =>
        utc.ToString("yyyy-MM-dd HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
