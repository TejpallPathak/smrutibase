using System.Globalization;
using System.Text;

namespace SmrutiBase;

/// <summary>
/// Go's time.Time: the instant, its location (<see cref="GoLocation"/>: UTC, Local or a fixed zone), and the offset
/// east of UTC in seconds and the zone's name at that instant ("" for a zone Go made up from an offset). The methods
/// are Go's (time.go and format.go, Go 1.27.5); the wall clock is the instant moved by the offset.
/// </summary>
internal readonly partial record struct GoTime(GoInstant Instant, int Offset, string Zone, GoLocation? Location = null)
{
    public static GoTime Utc(GoInstant t) => new(t, 0, "UTC", GoLocation.Utc);

    /// <summary>The instant in the local zone (Go's time.Local), with the zone's offset and abbreviation then.</summary>
    public static GoTime Local(GoInstant t)
    {
        var (offset, name) = GoZone.LocalAt(t);
        return new(t, offset, name, GoLocation.Local);
    }

    /// <summary>The time's location: Go's Location() (UTC for a time without one).</summary>
    public GoLocation Loc => Location ?? GoLocation.Utc;

    /// <summary>The instant in <paramref name="loc"/>: Go's t.In(loc).</summary>
    public static GoTime In(GoInstant t, GoLocation loc)
    {
        var (name, offset, _) = loc.Lookup(t);
        return new(t, offset, name, loc);
    }

    /// <summary>A .NET time as goja exports a JavaScript Date (a local DateTime) or as a UTC time.</summary>
    public static GoTime From(DateTime dt) => dt.Kind == DateTimeKind.Utc ? Utc(GoInstant.From(dt)) : Local(GoInstant.From(dt));

    /// <summary>
    /// Go's time.Parse(layout, value): a value with "Z" or "UTC" is in UTC; one with a numeric offset is in the local
    /// zone when that zone had this offset (and the name, if one was given) at the time, otherwise in a zone made up
    /// from the offset; one with only a zone name is in the local zone when the local zone uses that name, otherwise
    /// in a made-up zone of that name (offset 0, or GMT±h's hours); one with no zone is in UTC.
    /// </summary>
    public static bool TryParse(string layout, string value, out GoTime result)
    {
        result = default;
        if (!GoDate.Parse(layout, value, keepZone: false, out var wall, out var offset, out var name, out var utc)) return false;
        return FromParsed(wall, offset, name, utc, out result);
    }

    /// <summary>Go's time.Parse(layout, value), failing with Go's *time.ParseError text.</summary>
    public static GoTime Parse(string layout, string value)
    {
        if (!GoDate.Parse(layout, value, keepZone: false, out var wall, out var offset, out var name, out var utc, out var error))
            throw new GoHttp.GoNetError(GoHttp.GoStr.FromText(error ?? "parsing time " + GoDate.Quote(value)));
        FromParsed(wall, offset, name, utc, out var result);
        return result;
    }

    static bool FromParsed(GoInstant wall, int offset, string name, bool utc, out GoTime result)
    {
        if (utc || (offset == -1 && name.Length == 0))
        {
            result = Utc(wall);
            return true;
        }
        if (offset != -1)
        {
            var t = new GoInstant(wall.Sec - offset, wall.Nsec);
            var (localOffset, localName) = GoZone.LocalAt(t);
            result = localOffset == offset && (name.Length == 0 || name == localName)
                ? new(t, localOffset, localName, GoLocation.Local)
                : new(t, offset, name, GoLocation.Fixed(name, offset));
            return true;
        }
        if (GoZone.LocalOffsetByName(name, wall) is { } byName)
        {
            var t = new GoInstant(wall.Sec - byName, wall.Nsec);
            result = Local(t);
            return true;
        }
        var made = name.Length > 3 && name.StartsWith("GMT", StringComparison.Ordinal) && int.TryParse(name.AsSpan(3), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var hours) ? hours * 3600 : 0;
        result = new(new GoInstant(wall.Sec - made, wall.Nsec), made, name, GoLocation.Fixed(name, made));
        return true;
    }

    /// <summary>Go's Time.String(): "2006-01-02 15:04:05.999999999 -0700 MST" (a zone without a name shows "-0700" again).</summary>
    public override string ToString()
    {
        var sb = new StringBuilder(40);
        AppendWall(sb, ' ');
        if (Instant.Nsec != 0) sb.Append('.').Append(Instant.Nsec.ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0'));
        sb.Append(' ');
        AppendOffset(sb, colon: false);
        sb.Append(' ');
        if (Zone.Length > 0) sb.Append(Zone);
        else AppendOffset(sb, colon: false);
        return sb.ToString();
    }

    /// <summary>Go's Time.Format(time.RFC3339Nano): "2006-01-02T15:04:05.999999999Z07:00".</summary>
    public string Rfc3339Nano()
    {
        var sb = new StringBuilder(36);
        AppendWall(sb, 'T');
        if (Instant.Nsec != 0) sb.Append('.').Append(Instant.Nsec.ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0'));
        if (Offset == 0) return sb.Append('Z').ToString();
        AppendOffset(sb, colon: true);
        return sb.ToString();
    }

    private void AppendWall(StringBuilder sb, char separator)
    {
        // the wall clock: Go's "2006-01-02 15:04:05" of the instant moved by the offset
        var text = GoDate.GoString(new GoInstant(Instant.Sec + Offset, 0)); // "2006-01-02 15:04:05 +0000 UTC"
        var space = text.IndexOf(' ');
        sb.Append(text.AsSpan(0, space)).Append(separator).Append(text.AsSpan(space + 1, text.IndexOf(' ', space + 1) - space - 1));
    }

    // Go's -0700 / -07:00: the sign, hours and minutes (seconds of an odd offset are left out, as Go does here)
    private void AppendOffset(StringBuilder sb, bool colon)
    {
        var minutes = Offset / 60;
        sb.Append(minutes < 0 ? '-' : '+');
        minutes = Math.Abs(minutes);
        sb.Append((minutes / 60).ToString("D2", CultureInfo.InvariantCulture));
        if (colon) sb.Append(':');
        sb.Append((minutes % 60).ToString("D2", CultureInfo.InvariantCulture));
    }
}

/// <summary>Go's time.Local as Go names it: the zone's offset and abbreviation at an instant.</summary>
internal static partial class GoZone
{
    /// <summary>The local zone's offset (seconds east of UTC) and the abbreviation Go gives it at <paramref name="t"/>.</summary>
    public static (int Offset, string Name) LocalAt(GoInstant t)
    {
        var tz = TimeZoneInfo.Local;
        var utc = ToUtc(t);
        var offset = (int)tz.GetUtcOffset(utc).TotalSeconds;
        var dst = tz.IsDaylightSavingTime(utc);
        return (offset, Name(tz, dst));
    }

    /// <summary>Whether the local zone is on daylight saving time at <paramref name="t"/>.</summary>
    public static bool LocalIsDst(GoInstant t) => TimeZoneInfo.Local.IsDaylightSavingTime(ToUtc(t));

    /// <summary>The local zone's offset for a zone name it uses (Go's Location.lookupName), or null.</summary>
    public static int? LocalOffsetByName(string name, GoInstant wall)
    {
        var tz = TimeZoneInfo.Local;
        var utc = ToUtc(wall);
        // Go first looks for a zone of that name in effect at the time, then for any zone of that name.
        var offset = (int)tz.GetUtcOffset(utc).TotalSeconds;
        var dst = tz.IsDaylightSavingTime(utc);
        if (Name(tz, dst) == name) return offset;
        if (Name(tz, false) == name) return (int)tz.BaseUtcOffset.TotalSeconds;
        if (Name(tz, true) == name && tz.SupportsDaylightSavingTime) return (int)(tz.BaseUtcOffset + TimeSpan.FromHours(1)).TotalSeconds;
        return null;
    }

    private static DateTime ToUtc(GoInstant t)
    {
        var dt = t.ToDateTime();
        return dt == DateTime.MinValue ? new DateTime(1, 1, 1, 0, 0, 0, DateTimeKind.Utc) : dt;
    }

    // Go on Windows: the abbreviations its table gives the zone's standard name (or its registry key, which
    // toEnglishName finds for a translated name), else the capital letters of the names. Elsewhere the zone file's
    // abbreviations, which .NET gives as the names when globalization is invariant (as in SmrutiBase).
    private static string Name(TimeZoneInfo tz, bool dst)
    {
        if (tz.BaseUtcOffset == TimeSpan.Zero && !tz.SupportsDaylightSavingTime && tz.Id is "UTC" or "Etc/UTC" or "Etc/UCT" or "UCT" or "Universal" or "Zulu" or "Etc/Universal" or "Etc/Zulu")
            return "UTC";
        if (OperatingSystem.IsWindows())
        {
            if (WindowsAbbrs.TryGetValue(tz.StandardName, out var a) || WindowsAbbrs.TryGetValue(tz.Id, out a)) return dst ? a.Dst : a.Std;
            return ExtractCaps(dst ? tz.DaylightName : tz.StandardName);
        }
        return dst ? tz.DaylightName : tz.StandardName;
    }

    private static string ExtractCaps(string desc)
    {
        var sb = new StringBuilder();
        foreach (var c in desc)
            if (c is >= 'A' and <= 'Z') sb.Append(c);
        return sb.ToString();
    }
}
