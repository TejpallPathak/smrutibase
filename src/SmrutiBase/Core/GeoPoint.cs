using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SmrutiBase;

/// <summary>
/// PocketBase's geoPoint value (types.GeoPoint): a longitude and a latitude. A geoPoint field stores it as the JSON text
/// <c>{"lon":x,"lat":y}</c> in Go's encoding (<see cref="ToString"/>), so filters such as <c>loc = '{"lon":0,"lat":0}'</c>
/// and <c>loc.lat &gt; 40</c> see what PocketBase stores.
/// </summary>
public readonly record struct GeoPoint(double Lon, double Lat)
{
    /// <summary>The stored text of 0,0, a geoPoint field's empty value.</summary>
    internal const string ZeroText = "{\"lon\":0,\"lat\":0}";

    /// <summary>The point as PocketBase stores and prints it (GeoPoint.String(): Go's JSON of {"lon","lat"}).</summary>
    public override string ToString() => Format(Lon, Lat);

    /// <summary>The struct as Go's json reads it.</summary>
    internal static readonly GoShape Shape = GoShape.Struct("types.GeoPoint", ("lon", GoShape.Float64), ("lat", GoShape.Float64));

    /// <summary>
    /// What GeoPoint.Scan does with a value's JSON text: "" leaves the point as it is, null empties it, an object sets the
    /// members it has. Go's error when it can't be read.
    /// </summary>
    internal static string? Decode(byte[] json, ref GeoPoint point)
    {
        if (json.Length == 0) return null;
        if (GoJsonText.FirstError(json, whole: true) is { } broken) return Shape.FirstError(broken, exactNames: true);
        using var doc = SmrutiBase.Json.Parse(json);
        if (Shape.Check(doc.RootElement, exactNames: true) is { } error) return error;
        point = point.With(doc.RootElement);
        return null;
    }

    /// <summary>The point with the members of a JSON object that its <see cref="Shape"/> accepts, or 0,0 for null.</summary>
    internal GeoPoint With(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Object) return default;
        double Read(string name, double old) => v.TryGetProperty(name, out var x) ? x.ValueKind == JsonValueKind.Number ? x.GetDouble() : 0 : old;
        return new(Read("lon", Lon), Read("lat", Lat));
    }

    /// <summary>A stored geoPoint value as a point.</summary>
    internal static GeoPoint FromStored(object? stored)
    {
        var (lon, lat) = Read(stored);
        return new(lon, lat);
    }

    /// <summary>
    /// PocketBase's GeoPoint.Scan as Record.Set uses it (errors ignored): null, "" and non-objects give 0,0; a JSON string is
    /// decoded first; keys are case-sensitive; the first value that isn't a number stops the scan, keeping what was read.
    /// </summary>
    internal static string Scan(JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString();
            if (string.IsNullOrEmpty(s)) return ZeroText;
            try
            {
                using var doc = Json.Parse(s);
                return ScanObject(doc.RootElement);
            }
            catch (JsonException)
            {
                return ZeroText;
            }
        }
        return ScanObject(v);
    }

    internal static string ScanObject(JsonElement v)
    {
        double lon = 0, lat = 0;
        if (v.ValueKind != JsonValueKind.Object) return ZeroText;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in v.EnumerateObject())
        {
            if (!seen.Add(p.Name)) break; // duplicate names are an error in Go's json v2
            if (p.Name is not ("lon" or "lat")) continue;
            double value;
            if (p.Value.ValueKind == JsonValueKind.Number) value = p.Value.GetDouble();
            else if (p.Value.ValueKind == JsonValueKind.Null) value = 0;
            else break;
            if (p.Name == "lon") lon = value; else lat = value;
        }
        return Format(lon, lat);
    }

    internal static (double Lon, double Lat) Read(object? stored)
    {
        if (stored is not string s || s.Length == 0) return (0, 0);
        try
        {
            using var doc = Json.Parse(s);
            var r = doc.RootElement;
            return (r.TryGetProperty("lon", out var lon) && lon.ValueKind == JsonValueKind.Number ? lon.GetDouble() : 0,
                    r.TryGetProperty("lat", out var lat) && lat.ValueKind == JsonValueKind.Number ? lat.GetDouble() : 0);
        }
        catch (JsonException)
        {
            return (0, 0);
        }
    }

    internal static string Format(double lon, double lat) => "{\"lon\":" + GoFloat.Json(lon) + ",\"lat\":" + GoFloat.Json(lat) + "}";
}

/// <summary>Go's float64 text forms, for values PocketBase stores or compares as text.</summary>
internal static class GoFloat
{
    /// <summary>encoding/json: plain notation unless |x| &lt; 1e-6 or |x| &gt;= 1e21 (then 1e-7, 1.5e+21).</summary>
    public static string Json(double d)
    {
        if (!double.IsFinite(d)) return "0";
        if (d == 0) return double.IsNegative(d) ? "-0" : "0";
        var abs = Math.Abs(d);
        var (digits, point) = Shortest(abs);
        var sb = new StringBuilder(32);
        if (d < 0) sb.Append('-');
        if (abs < 1e-6 || abs >= 1e21) AppendExp(sb, digits, point - 1, minExpDigits: 1);
        else AppendPlain(sb, digits, point);
        return sb.ToString();
    }

    /// <summary>A member with this number as Go's json writes it: .NET writes 1E+15 and 1E-05 where Go writes the digits, or its own 1e+21.</summary>
    public static void Write(Utf8JsonWriter w, string key, double d)
    {
        // JSON has none of these; what Go says about them reaches a script
        if (!double.IsFinite(d)) throw new NotSupportedException($"json: cannot marshal from Go float64 within \"/{key}\": unsupported value: {(double.IsNaN(d) ? "NaN" : d > 0 ? "+Inf" : "-Inf")}");
        if (Math.Abs(d) is var abs && (abs >= 1e15 || (abs < 1e-4 && abs != 0)))
        {
            w.WritePropertyName(key);
            w.WriteRawValue(Json(d), skipInputValidation: true);
        }
        else w.WriteNumber(key, d);
    }

    /// <summary>encoding/json for a float32: its own shortest digits, with the same switch to exponent form as <see cref="Json"/>.</summary>
    public static string Json32(float f)
    {
        if (!float.IsFinite(f)) return "0";
        if (f == 0) return float.IsNegative(f) ? "-0" : "0";
        var abs = Math.Abs(f);
        var (digits, point) = Shortest(abs.ToString("R", CultureInfo.InvariantCulture));
        var sb = new StringBuilder(32);
        if (f < 0) sb.Append('-');
        if (abs < 1e-6f || abs >= 1e21f) AppendExp(sb, digits, point - 1, minExpDigits: 1);
        else AppendPlain(sb, digits, point);
        return sb.ToString();
    }

    /// <summary>strconv.FormatFloat(x, 'g', -1, 64), as database/sql turns a REAL into a string: exponent form below 1e-4 or from 1e6.</summary>
    public static string G(double d)
    {
        if (double.IsNaN(d)) return "NaN";
        if (double.IsInfinity(d)) return d > 0 ? "+Inf" : "-Inf";
        if (d == 0) return double.IsNegative(d) ? "-0" : "0";
        var (digits, point) = Shortest(Math.Abs(d));
        var sb = new StringBuilder(32);
        if (d < 0) sb.Append('-');
        var exp = point - 1;
        if (exp < -4 || exp >= 6) AppendExp(sb, digits, exp, minExpDigits: 2);
        else AppendPlain(sb, digits, point);
        return sb.ToString();
    }

    /// <summary>strconv.FormatFloat(x, 'f', -1, 64): the shortest digits, never in exponent form.</summary>
    public static string F(double d)
    {
        if (double.IsNaN(d)) return "NaN";
        if (double.IsInfinity(d)) return d > 0 ? "+Inf" : "-Inf";
        if (d == 0) return double.IsNegative(d) ? "-0" : "0";
        var (digits, point) = Shortest(Math.Abs(d));
        var sb = new StringBuilder(32);
        if (d < 0) sb.Append('-');
        AppendPlain(sb, digits, point);
        return sb.ToString();
    }

    /// <summary>strconv.FormatFloat(float64(x), 'f', -1, 32): the shortest digits of a float32, never in exponent form.</summary>
    public static string F32(float f)
    {
        if (float.IsNaN(f)) return "NaN";
        if (float.IsInfinity(f)) return f > 0 ? "+Inf" : "-Inf";
        if (f == 0) return float.IsNegative(f) ? "-0" : "0";
        var (digits, point) = Shortest(Math.Abs(f).ToString("R", CultureInfo.InvariantCulture));
        var sb = new StringBuilder(32);
        if (f < 0) sb.Append('-');
        AppendPlain(sb, digits, point);
        return sb.ToString();
    }

    /// <summary>The shortest round-trip digits of a positive number and where the decimal point goes.</summary>
    private static (string Digits, int Point) Shortest(double abs) => Shortest(abs.ToString("R", CultureInfo.InvariantCulture));

    private static (string Digits, int Point) Shortest(string r)
    {
        var mantissa = r;
        var exp = 0;
        var e = r.IndexOfAny(['E', 'e']);
        if (e >= 0)
        {
            mantissa = r[..e];
            exp = int.Parse(r[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        }
        var dot = mantissa.IndexOf('.');
        var digits = dot < 0 ? mantissa : mantissa.Remove(dot, 1);
        var point = (dot < 0 ? mantissa.Length : dot) + exp;
        var lead = 0;
        while (lead < digits.Length - 1 && digits[lead] == '0') { lead++; point--; }
        digits = digits[lead..].TrimEnd('0');
        return (digits.Length == 0 ? "0" : digits, point);
    }

    private static void AppendExp(StringBuilder sb, string digits, int exp, int minExpDigits)
    {
        sb.Append(digits[0]);
        if (digits.Length > 1) sb.Append('.').Append(digits, 1, digits.Length - 1);
        sb.Append('e').Append(exp < 0 ? '-' : '+');
        var xs = Math.Abs(exp).ToString(CultureInfo.InvariantCulture);
        // encoding/json trims e-07 to e-7 but keeps two digits for positive exponents (which start at 21 there).
        if (xs.Length < minExpDigits || (minExpDigits == 1 && exp >= 0 && xs.Length < 2)) sb.Append('0');
        sb.Append(xs);
    }

    private static void AppendPlain(StringBuilder sb, string digits, int point)
    {
        if (point <= 0) sb.Append("0.").Append('0', -point).Append(digits);
        else if (point >= digits.Length) sb.Append(digits).Append('0', point - digits.Length);
        else sb.Append(digits, 0, point).Append('.').Append(digits, point, digits.Length - point);
    }
}
