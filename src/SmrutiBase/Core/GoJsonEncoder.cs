using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace SmrutiBase;

/// <summary>
/// JSON strings escaped as Go's json v2 escapes them, which is what PocketBase answers and stores: only '"', '\' and the
/// control characters (\b, \t, \n, \f and \r by name, the others as \u00xx). Everything else is sent as UTF-8, so text in
/// Hindi or an emoji takes its own size, where .NET's default encoder writes \uXXXX for each letter and for ', +, &lt;, &gt;
/// and &amp; too. Safe because no answer puts JSON into HTML: it goes out as application/json with nosniff.
/// </summary>
internal sealed class GoJsonEncoder : JavaScriptEncoder
{
    public static readonly GoJsonEncoder Instance = new();

    /// <summary>For every <see cref="Utf8JsonWriter"/> whose JSON leaves the server or is stored.</summary>
    public static readonly JsonWriterOptions Options = new() { Encoder = Instance, MaxDepth = Json.MaxDepth };

    private const string Escaped = "\u0000\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u0009\u000a\u000b\u000c\u000d\u000e\u000f"
        + "\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001a\u001b\u001c\u001d\u001e\u001f\"\\";
    private static readonly SearchValues<char> Chars = SearchValues.Create(Escaped);
    private static readonly SearchValues<byte> Bytes = SearchValues.Create(Encoding.ASCII.GetBytes(Escaped));

    private GoJsonEncoder() { }

    public override int MaxOutputCharactersPerInputCharacter => 6;

    public override bool WillEncode(int unicodeScalar) => unicodeScalar is < 0x20 or '"' or '\\';

    public override unsafe int FindFirstCharacterToEncode(char* text, int textLength)
    {
        var span = new ReadOnlySpan<char>(text, textLength);
        var first = span.IndexOfAny(Chars);
        // a lone half of a surrogate pair has no UTF-8 form: Encode writes U+FFFD for it
        var clean = first < 0 ? span : span[..first];
        for (var from = 0; ;)
        {
            var at = clean[from..].IndexOfAnyInRange('\uD800', '\uDFFF');
            if (at < 0) return first;
            at += from;
            if (!char.IsHighSurrogate(clean[at]) || at + 1 >= clean.Length || !char.IsLowSurrogate(clean[at + 1])) return at;
            from = at + 2;
        }
    }

    public override int FindFirstCharacterToEncodeUtf8(ReadOnlySpan<byte> utf8Text)
    {
        var first = utf8Text.IndexOfAny(Bytes);
        return first >= 0 || Utf8.IsValid(utf8Text) ? first : base.FindFirstCharacterToEncodeUtf8(utf8Text);
    }

    public override unsafe bool TryEncodeUnicodeScalar(int unicodeScalar, char* buffer, int bufferLength, out int numberOfCharactersWritten)
    {
        var to = new Span<char>(buffer, bufferLength);
        var name = unicodeScalar switch
        {
            '"' => '"', '\\' => '\\', '\b' => 'b', '\t' => 't', '\n' => 'n', '\f' => 'f', '\r' => 'r', _ => '\0',
        };
        if (name != '\0')
        {
            numberOfCharactersWritten = 0;
            if (to.Length < 2) return false;
            to[0] = '\\';
            to[1] = name;
            numberOfCharactersWritten = 2;
            return true;
        }
        if (unicodeScalar < 0x20)
        {
            numberOfCharactersWritten = 0;
            if (to.Length < 6) return false;
            "\\u00".CopyTo(to);
            unicodeScalar.TryFormat(to[4..], out _, "x2", CultureInfo.InvariantCulture);
            numberOfCharactersWritten = 6;
            return true;
        }
        // U+FFFD in place of text that isn't valid Unicode, or a character the caller asked for by itself
        return new Rune(unicodeScalar).TryEncodeToUtf16(to, out numberOfCharactersWritten);
    }
}
