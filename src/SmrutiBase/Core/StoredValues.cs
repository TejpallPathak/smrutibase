using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace SmrutiBase;

/// <summary>
/// What a stored value means to its field: PocketBase reads every column as a nullable string and gives it to the field's
/// PrepareValue. A column can hold something else than the field writes: SQLite itself turns a json field's <c>5</c> into the
/// integer 5 (its column type JSON has numeric affinity), a view computes its values, and another program may have written
/// the row. A value in the form that the field writes is left as it is, which is nearly always the case.
/// </summary>
internal static class StoredValues
{
    private const long MaxExact = 1L << 53;

    /// <summary>The value for a record; null for NULL, which every reader of a record's values takes as the field's empty value.</summary>
    public static object? Of(Field f, object? raw)
    {
        if (raw is null) return null;
        switch (f.Type)
        {
            case "number":
                return raw switch
                {
                    double => raw,
                    long l => l is >= -MaxExact and <= MaxExact ? raw : (double)l,
                    _ => GoCast.ToFloat64(Text(raw)),
                };
            case "bool":
                return raw is 0L or 1L ? raw : GoCast.ToBool(Text(raw)) ? 1L : 0L;
            case "date" or "autodate":
                return raw is string date && IsDate(date) ? raw : GoDate.Format(GoDate.ParseDateTime(Text(raw)));
            case "json":
                return raw is string { Length: > 0 } json && (json[0] is '{' or '[' or '"') && IsJson(json) ? raw : Rec.JsonFieldValue(Text(raw));
            case "geoPoint":
                return raw is string point && IsPoint(point) ? raw : Point(raw);
            case "select" or "relation" or "file":
                if (f.IsMulti)
                {
                    if (raw is string list && IsList(list)) return raw;
                    return Rec.JsonList(GoCast.ToUniqueStringSlice(Text(raw)));
                }
                // one value: the last one of a list, which the field held while it took several
                if (raw is string one && !one.Contains('[')) return raw;
                return GoCast.ToUniqueStringSlice(Text(raw)) is { Count: > 0 } several ? several[^1] : "";
            default:
                return raw as string ?? Text(raw);
        }
    }

    // database/sql's text of a driver value
    private static string Text(object raw) => raw switch
    {
        string s => s,
        long l => l.ToString(CultureInfo.InvariantCulture),
        double d => GoFloat.G(d),
        byte[] b => GoUtf8.Decode(b),
        _ => Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "",
    };

    // PocketBase's own form of a time, "2024-01-02 03:04:05.678Z", or no time. A day past the 28th is checked by the parser.
    private static bool IsDate(string s)
    {
        if (s.Length == 0) return true;
        if (s.Length != 24 || s[4] != '-' || s[7] != '-' || s[10] != ' ' || s[13] != ':' || s[16] != ':' || s[19] != '.' || s[23] != 'Z') return false;
        return Digits(s, 0, 4) > 1 && Digits(s, 5, 2) is >= 1 and <= 12 && Digits(s, 8, 2) is >= 1 and <= 28 && Digits(s, 11, 2) is >= 0 and < 24
            && Digits(s, 14, 2) is >= 0 and < 60 && Digits(s, 17, 2) is >= 0 and < 60 && Digits(s, 20, 3) >= 0;
    }

    private static int Digits(string s, int at, int count)
    {
        var n = 0;
        for (var i = at; i < at + count; i++)
        {
            if (!char.IsAsciiDigit(s[i])) return -1;
            n = n * 10 + (s[i] - '0');
        }
        return n;
    }

    // A list as the field writes it, ["a","b"]: only texts, none of them empty, escaped or there twice.
    private static bool IsList(string s)
    {
        if (s == "[]") return true;
        if (s.Length < 5 || s[0] != '[' || s[^1] != ']') return false;
        const int Most = 64;
        Span<(int Start, int Length)> items = stackalloc (int, int)[Most];
        var count = 0;
        for (var at = 1; ;)
        {
            if (count == Most || s[at] != '"') return false;
            var length = s.AsSpan(at + 1).IndexOfAny('"', '\\');
            if (length <= 0 || s[at + 1 + length] == '\\') return false;
            var item = s.AsSpan(at + 1, length);
            if (item.IndexOfAnyInRange('\0', '\x1f') >= 0) return false;
            for (var i = 0; i < count; i++)
                if (items[i].Length == length && item.SequenceEqual(s.AsSpan(items[i].Start, length))) return false;
            items[count++] = (at + 1, length);
            at += length + 2;
            if (at == s.Length - 1) return true;
            if (at >= s.Length - 2 || s[at] != ',') return false;
            at++;
        }
    }

    private static bool IsJson(string s)
    {
        var bytes = ArrayPool<byte>.Shared.Rent(System.Text.Encoding.UTF8.GetMaxByteCount(s.Length));
        try
        {
            var reader = new Utf8JsonReader(bytes.AsSpan(0, System.Text.Encoding.UTF8.GetBytes(s, bytes)), new JsonReaderOptions { MaxDepth = Json.MaxDepth });
            while (reader.Read()) { }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    // {"lon":1.5,"lat":-2} with numbers as Go writes them
    private static bool IsPoint(string s)
    {
        if (s == GeoPoint.ZeroText) return true;
        const string Lon = "{\"lon\":", Lat = ",\"lat\":";
        if (!s.StartsWith(Lon, StringComparison.Ordinal) || s[^1] != '}') return false;
        var lat = s.IndexOf(Lat, StringComparison.Ordinal);
        return lat > 0 && IsPlainNumber(s.AsSpan(Lon.Length, lat - Lon.Length)) && IsPlainNumber(s.AsSpan(lat + Lat.Length, s.Length - 1 - lat - Lat.Length));
    }

    private static bool IsPlainNumber(ReadOnlySpan<char> s)
    {
        if (s is ['-', .. var positive]) s = positive;
        var dot = s.IndexOf('.');
        ReadOnlySpan<char> whole = dot < 0 ? s : s[..dot], part = dot < 0 ? default : s[(dot + 1)..];
        if (whole.Length is 0 or > 15 || whole.ContainsAnyExceptInRange('0', '9') || (whole.Length > 1 && whole[0] == '0')) return false;
        return dot < 0 || (part.Length is > 0 and < 15 && whole.Length + part.Length <= 15 && !part.ContainsAnyExceptInRange('0', '9') && part[^1] != '0' && (whole is not "0" || part[0] != '0'));
    }

    private static readonly GoShape PointShape = GoShape.Struct("types.GeoPoint", ("lon", GoShape.Float64), ("lat", GoShape.Float64));

    // GeoPoint.Scan, whose error refuses the whole record
    private static string Point(object raw)
    {
        var s = Text(raw);
        if (s.Length == 0) return GeoPoint.ZeroText;
        var bytes = raw as byte[] ?? System.Text.Encoding.UTF8.GetBytes(s);
        string? error;
        if (GoJsonText.FirstError(bytes, whole: true) is { } broken) error = PointShape.FirstError(broken, exactNames: true);
        else
        {
            using var doc = Json.Parse(bytes);
            error = PointShape.Check(doc.RootElement, exactNames: true);
            if (error is null) return GeoPoint.ScanObject(doc.RootElement);
        }
        throw new StoredValueException("[GeoPoint] unable to scan value " + s + ": " + error);
    }
}

/// <summary>A stored value that its field can't read, so the record can't be read either (PocketBase's PrepareValue error).</summary>
internal sealed class StoredValueException(string message) : Exception(message);
