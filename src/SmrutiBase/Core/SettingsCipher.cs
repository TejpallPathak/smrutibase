namespace SmrutiBase;

/// <summary>
/// PocketBase's security.Encrypt and Decrypt, which its settings are stored with when <c>--encryptionEnv</c> names a
/// variable that holds a key: AES-GCM (a key of 32 bytes; 16 and 24 also work, as in Go), a random nonce in front, in
/// base64. A value one server wrote opens on the other. The errors are Go's.
/// </summary>
internal static class SettingsCipher
{
    public static string Encrypt(ReadOnlySpan<byte> data, string key)
    {
        var gcm = new ManagedAesGcm(System.Text.Encoding.UTF8.GetBytes(key));
        var nonce = new byte[ManagedAesGcm.NonceSize];
        Crypto.Fill(nonce);
        return GoBase64.Std.Encode([.. nonce, .. gcm.Seal(nonce, data, default)]);
    }

    public static byte[] Decrypt(string text, string key)
    {
        var gcm = new ManagedAesGcm(System.Text.Encoding.UTF8.GetBytes(key));
        var all = GoBase64.Std.Decode(text);
        // too short for a nonce: Go's slice expression panics here
        if (all.Length < ManagedAesGcm.NonceSize) throw new InvalidOperationException("cipher: message too short");
        return gcm.Open(all.AsSpan(0, ManagedAesGcm.NonceSize), all.AsSpan(ManagedAesGcm.NonceSize), default)
            ?? throw new InvalidOperationException("cipher: message authentication failed");
    }
}
