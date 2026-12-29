using System.Globalization;
using System.Text;

namespace SmrutiBase;

/// <summary>
/// An instant as Go's time.Time keeps it for PocketBase's types.DateTime: seconds since the Unix epoch (UTC) and
/// nanoseconds. Go's zero time (0001-01-01 00:00:00 UTC) is <see cref="Zero"/>; years before 1 (which Go's parser can give,
/// for example year 0 for "3:04PM") can be held, unlike <see cref="DateTime"/>.
/// </summary>
internal readonly record struct GoInstant(long Sec, int Nsec)
{
    /// <summary>Unix seconds of 0001-01-01 00:00:00 UTC.</summary>
    public const long ZeroSec = -62135596800;

    public static readonly GoInstant Zero = new(ZeroSec, 0);

    public bool IsZero => Sec == ZeroSec && Nsec == 0;

    /// <summary>
    /// Where the time was read, for what a script sees of a DateTime's time() (<see cref="Time"/>): null is UTC. Two instants are
    /// the same wherever they were read.
    /// </summary>
    internal GoLocation? Location { get; init; }

    public bool Equals(GoInstant other) => Sec == other.Sec && Nsec == other.Nsec;

    public override int GetHashCode() => HashCode.Combine(Sec, Nsec);

    /// <summary>The instant as Go's time.Time, in its location.</summary>
    internal GoTime Time => Location is null ? GoTime.Utc(this) : GoTime.In(this with { Location = null }, Location);

    /// <summary>The instant of a time, with the place it is shown in.</summary>
    internal static GoInstant Of(GoTime time) => time.Instant with { Location = ReferenceEquals(time.Loc, GoLocation.Utc) ? null : time.Loc };

    /// <summary>Go's Time.Compare: -1, 0 or +1.</summary>
    public int CompareTo(GoInstant other) => Sec != other.Sec ? Sec.CompareTo(other.Sec) : Nsec.CompareTo(other.Nsec);

    public static GoInstant From(DateTime dt)
    {
        var utc = dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : dt;
        var ticks = utc.Ticks - DateTime.UnixEpoch.Ticks;
        var sec = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out var rest);
        if (rest < 0) { sec--; rest += TimeSpan.TicksPerSecond; }
        return new(sec, (int)rest * 100);
    }

    public static GoInstant From(DateTimeOffset dto) => From(dto.UtcDateTime);

    /// <summary>The instant as a UTC <see cref="DateTime"/>; <see cref="DateTime.MinValue"/> for the zero time and for years .NET can't hold.</summary>
    public DateTime ToDateTime()
    {
        if (IsZero || Sec < ZeroSec || Sec > 253402300799) return DateTime.MinValue;
        return new DateTime(DateTime.UnixEpoch.Ticks + Sec * TimeSpan.TicksPerSecond + Nsec / 100, DateTimeKind.Utc);
    }
}

/// <summary>
/// Go's time.Parse (time/format.go, Go 1.25) and the date parsing PocketBase does on top of it: types.ParseDateTime,
/// which tries PocketBase's own layout and then spf13/cast's ToTime (v1.10.0: its 24 layouts in order).
/// </summary>
internal static class GoDate
{
    /// <summary>PocketBase's types.DefaultDateLayout.</summary>
    public const string DefaultLayout = "2006-01-02 15:04:05.000Z";

    // std values of nextStdChunk; the low 16 bits are the kind, the high bits the fraction digits and separator.
    private const int StdNeedDate = 1 << 8, StdNeedYday = 1 << 9, StdNeedClock = 1 << 10, StdArgShift = 16, StdSeparatorShift = 28;
    private const int StdMask = (1 << StdArgShift) - 1;
    private const int StdLongMonth = 1 + StdNeedDate, StdMonth = 2 + StdNeedDate, StdNumMonth = 3 + StdNeedDate, StdZeroMonth = 4 + StdNeedDate,
        StdLongWeekDay = 5 + StdNeedDate, StdWeekDay = 6 + StdNeedDate, StdDay = 7 + StdNeedDate, StdUnderDay = 8 + StdNeedDate, StdZeroDay = 9 + StdNeedDate,
        StdUnderYearDay = 10 + StdNeedYday, StdZeroYearDay = 11 + StdNeedYday,
        StdHour = 12 + StdNeedClock, StdHour12 = 13 + StdNeedClock, StdZeroHour12 = 14 + StdNeedClock, StdMinute = 15 + StdNeedClock,
        StdZeroMinute = 16 + StdNeedClock, StdSecond = 17 + StdNeedClock, StdZeroSecond = 18 + StdNeedClock,
        StdLongYear = 19 + StdNeedDate, StdYear = 20 + StdNeedDate, StdPM = 21 + StdNeedClock, Stdpm = 22 + StdNeedClock,
        StdTZ = 23, StdISO8601TZ = 24, StdISO8601SecondsTZ = 25, StdISO8601ShortTZ = 26, StdISO8601ColonTZ = 27, StdISO8601ColonSecondsTZ = 28,
        StdNumTZ = 29, StdNumSecondsTz = 30, StdNumShortTZ = 31, StdNumColonTZ = 32, StdNumColonSecondsTZ = 33, StdFracSecond0 = 34, StdFracSecond9 = 35;

    private static readonly int[] Std0x = [StdZeroMonth, StdZeroDay, StdZeroHour12, StdZeroMinute, StdZeroSecond, StdYear];
    private static readonly string[] LongDayNames = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
    private static readonly string[] ShortDayNames = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
    private static readonly string[] ShortMonthNames = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
    private static readonly string[] LongMonthNames = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];

    // cast's internal.TimeFormats: the layout and whether the result keeps its zone (numeric zones and time-only layouts)
    // or is re-dated in UTC with the same wall clock (no zone, or a zone name only).
    private static readonly (string Layout, bool KeepZone)[] CastFormats =
    [
        ("2006-01-02", false),
        ("2006-01-02T15:04:05Z07:00", true), // RFC3339
        ("2006-01-02T15:04:05", false),
        ("Mon, 02 Jan 2006 15:04:05 -0700", true), // RFC1123Z
        ("Mon, 02 Jan 2006 15:04:05 MST", false), // RFC1123
        ("02 Jan 06 15:04 -0700", true), // RFC822Z
        ("02 Jan 06 15:04 MST", false), // RFC822
        ("Monday, 02-Jan-06 15:04:05 MST", false), // RFC850
        ("2006-01-02 15:04:05.999999999 -0700 MST", true),
        ("2006-01-02T15:04:05-0700", true),
        ("2006-01-02 15:04:05Z0700", true),
        ("2006-01-02 15:04:05", false),
        ("Mon Jan _2 15:04:05 2006", false), // ANSIC
        ("Mon Jan _2 15:04:05 MST 2006", false), // UnixDate
        ("Mon Jan 02 15:04:05 -0700 2006", true), // RubyDate
        ("2006-01-02 15:04:05Z07:00", true),
        ("02 Jan 2006", false),
        ("2006-01-02 15:04:05 -07:00", true),
        ("2006-01-02 15:04:05 -0700", true),
        ("3:04PM", true), // Kitchen
        ("Jan _2 15:04:05", true), // Stamp
        ("Jan _2 15:04:05.000", true),
        ("Jan _2 15:04:05.000000", true),
        ("Jan _2 15:04:05.000000000", true),
    ];

    /// <summary>
    /// PocketBase's types.ParseDateTime, errors ignored (as Record.Set and the getters use it): a time is taken as is,
    /// "" and null give the zero time, a string is read with PocketBase's layout and then cast's layouts, an integer is Unix
    /// seconds, and anything else is turned into a string first (cast.ToString) and read the same way.
    /// </summary>
    public static GoInstant ParseDateTime(object? value)
    {
        switch (value)
        {
            case GoInstant t: return t;
            case DateTime dt: return GoInstant.From(dt);
            case DateTimeOffset dto: return GoInstant.From(dto);
            case GoTime time: return time.Instant;
            case string s:
                if (s.Length == 0) return GoInstant.Zero;
                return Parse(DefaultLayout, s, keepZone: true, out var t1) ? t1 : CastToTime(s);
            case int or long or uint or ulong: // cast.ToTime: time.Unix(v, 0)
                return new(GoCast.ToInt64(value), 0);
            default:
                var str = GoCast.ToString(value);
                return str.Length == 0 ? GoInstant.Zero : CastToTime(str);
        }
    }

    /// <summary>
    /// As <see cref="ParseDateTime"/>, with the place each time is in, which a script's DateTime keeps: a text with a zone is in
    /// that zone, a JavaScript Date and a number of seconds in the server's.
    /// </summary>
    internal static GoInstant ParseWithPlace(object? value)
    {
        switch (value)
        {
            case GoTime time: return GoInstant.Of(time);
            case DateTime { Kind: DateTimeKind.Local } dt: return GoInstant.From(dt) with { Location = GoLocation.Local };
            case int or long or uint or ulong: return ParseDateTime(value) with { Location = GoLocation.Local };
            case null or GoInstant or DateTime or DateTimeOffset: return ParseDateTime(value);
            default:
                var text = value as string ?? GoCast.ToString(value);
                if (text.Length == 0) return GoInstant.Zero;
                return value is string && Parse(DefaultLayout, text, keepZone: true, out var t) ? t : CastToTime(text, GoLocation.Utc);
        }
    }

    /// <summary>cast.ToTime for a string: the first of cast's layouts that reads it; the zero time if none does.</summary>
    public static GoInstant CastToTime(string s)
    {
        foreach (var (layout, keepZone) in CastFormats)
            if (Parse(layout, s, keepZone, out var t)) return t;
        return GoInstant.Zero;
    }

    /// <summary>
    /// cast.ToTimeInDefaultLocation: as <see cref="CastToTime(string)"/>, but a layout without a numeric zone is read as a wall
    /// clock in <paramref name="location"/>.
    /// </summary>
    internal static GoInstant CastToTime(string s, GoLocation location)
    {
        foreach (var (layout, keepZone) in CastFormats)
        {
            if (!Parse(layout, s, keepZone, out var t)) continue;
            if (keepZone) return GoTime.TryParse(layout, s, out var there) ? GoInstant.Of(there) : t;
            var days = Math.DivRem(t.Sec, 86400L, out var sec);
            if (sec < 0) { sec += 86400; days--; }
            var (y, m, d) = CivilFromDays(days);
            return GoInstant.Of(GoTime.Date(y, m, d, 0, 0, sec, t.Nsec, location));
        }
        return GoInstant.Zero;
    }

    /// <summary>PocketBase's DateTime.String(): its layout in UTC, or "" for the zero time.</summary>
    public static string Format(GoInstant t) => t.IsZero ? "" : FormatUtc(t, millis: true);

    /// <summary>Go's Time.String() for a time in UTC ("2006-01-02 15:04:05.999999999 +0000 UTC"), as cast.ToString gives it.</summary>
    public static string GoString(GoInstant t)
    {
        var sb = new StringBuilder(FormatUtc(t, millis: false));
        if (t.Nsec != 0) sb.Append('.').Append(t.Nsec.ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0'));
        return sb.Append(" +0000 UTC").ToString();
    }

    /// <summary>Go's Time.MarshalJSON for a time in UTC (RFC 3339 with the nanoseconds trimmed): "2020-01-01T00:00:00.5Z".</summary>
    public static string Rfc3339Nano(GoInstant t)
    {
        var sb = new StringBuilder(FormatUtc(t, millis: false)).Replace(' ', 'T');
        if (t.Nsec != 0) sb.Append('.').Append(t.Nsec.ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0'));
        return sb.Append('Z').ToString();
    }

    private static string FormatUtc(GoInstant t, bool millis)
    {
        var days = Math.DivRem(t.Sec, 86400, out var secOfDay);
        if (secOfDay < 0) { secOfDay += 86400; days--; }
        var (y, m, d) = CivilFromDays(days);
        var sb = new StringBuilder(24);
        // Go's appendInt with width 4: zero-padded, a minus sign before the padding.
        if (y < 0) sb.Append('-').Append((-y).ToString("D4", CultureInfo.InvariantCulture));
        else sb.Append(y.ToString("D4", CultureInfo.InvariantCulture));
        sb.Append('-').Append(m.ToString("D2", CultureInfo.InvariantCulture)).Append('-').Append(d.ToString("D2", CultureInfo.InvariantCulture)).Append(' ')
          .Append((secOfDay / 3600).ToString("D2", CultureInfo.InvariantCulture)).Append(':')
          .Append((secOfDay / 60 % 60).ToString("D2", CultureInfo.InvariantCulture)).Append(':')
          .Append((secOfDay % 60).ToString("D2", CultureInfo.InvariantCulture));
        if (millis) sb.Append('.').Append((t.Nsec / 1_000_000).ToString("D3", CultureInfo.InvariantCulture)).Append('Z');
        return sb.ToString();
    }

    /// <summary>
    /// Go's time.Parse(layout, value) with the instant in <paramref name="t"/>. With <paramref name="keepZone"/> false the
    /// date and clock read are taken as UTC whatever zone the value names (cast's re-dating of layouts without a numeric
    /// zone). A zone name counts as offset 0, but GMT±h moves the clock by its hours: Go reads the clock as UTC and shows it in
    /// that zone, and cast takes what it shows ("00:00:00 GMT+3" is 03:00 UTC).
    /// </summary>
    public static bool Parse(string layout, string value, bool keepZone, out GoInstant t)
    {
        if (!Parse(layout, value, keepZone, out t, out var offset, out var name, out var utc)) return false;
        if (!keepZone && !utc && offset == -1) t = new(t.Sec + GmtOffset(name), t.Nsec);
        return true;
    }

    /// <summary>The offset in seconds that the zone names GMT+h and GMT-h stand for; 0 for any other name.</summary>
    internal static int GmtOffset(string name) =>
        name.Length > 3 && name.StartsWith("GMT", StringComparison.Ordinal) && Atoi(name[3..], out var hours) ? hours * 3600 : 0;

    /// <summary>
    /// As <see cref="Parse(string, string, bool, out GoInstant)"/>, with the zone the value gave: a numeric offset in
    /// seconds (-1 for none), a zone name ("" for none), and whether it said UTC ("Z" or "UTC").
    /// </summary>
    internal static bool Parse(string layout, string value, bool keepZone, out GoInstant t, out int offset, out string name, out bool utc)
    {
        var ok = ParseCore(layout, value, keepZone, out t, out var zone, out _);
        (offset, name, utc) = zone;
        return ok;
    }

    /// <summary>
    /// As <see cref="Parse(string, string, bool, out GoInstant, out int, out string, out bool)"/>, with Go's
    /// <c>*time.ParseError</c> text when the value can't be read ("parsing time \"x\" as \"2006\": cannot parse ...").
    /// </summary>
    internal static bool Parse(string layout, string value, bool keepZone, out GoInstant t, out int offset, out string name, out bool utc, out string? error)
    {
        var ok = ParseCore(layout, value, keepZone, out t, out var zone, out error);
        (offset, name, utc) = zone;
        return ok;
    }

    // time.ParseError.Error()
    static string ParseError(string layout, string value, string layoutElem, string valueElem, string message) =>
        message.Length == 0
            ? "parsing time " + Quote(value) + " as " + Quote(layout) + ": cannot parse " + Quote(valueElem) + " as " + Quote(layoutElem)
            : "parsing time " + Quote(value) + message;

    /// <summary>The time package's quote: ASCII as it is (with \" and \\), other bytes as \x escapes of their UTF-8.</summary>
    internal static string Quote(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('"');
        Span<byte> bytes = stackalloc byte[4];
        foreach (var rune in s.EnumerateRunes())
        {
            var c = rune.Value;
            if (c >= 0x80 || c < ' ')
            {
                var n = rune.EncodeToUtf8(bytes);
                for (var j = 0; j < n; j++) sb.Append("\\x").Append("0123456789abcdef"[bytes[j] >> 4]).Append("0123456789abcdef"[bytes[j] & 0xF]);
            }
            else
            {
                if (c is '"' or '\\') sb.Append('\\');
                sb.Append((char)c);
            }
        }
        return sb.Append('"').ToString();
    }

    private static bool ParseCore(string layout, string value, bool keepZone, out GoInstant t, out (int Offset, string Name, bool Utc) zone, out string? error)
    {
        t = GoInstant.Zero;
        error = null;
        string? failText = null;
        var alayout = layout;
        var avalue = value;
        zone = (-1, "", false);
        var amSet = false;
        var pmSet = false;
        int year = 0, month = -1, day = -1, yday = -1, hour = 0, min = 0, sec = 0, nsec = 0;
        var zoneOffset = -1;
        var zoneName = "";
        var utcZone = false;

        while (true)
        {
            var (prefix, std, suffix) = NextStdChunk(layout);
            var stdstr = layout[prefix.Length..(layout.Length - suffix.Length)];
            if (!Skip(ref value, prefix))
            {
                error = ParseError(alayout, avalue, prefix, value, "");
                return false;
            }
            if (std == 0)
            {
                zone = (zoneOffset, zoneName, utcZone);
                if (value.Length != 0)
                {
                    error = ParseError(alayout, avalue, "", value, ": extra text: " + Quote(value));
                    return false;
                }
                var finished = Finish(out t);
                error = failText;
                return finished;
            }
            layout = suffix;
            var hold = value;
            var ok = true;
            var range = false;
            string? rangeName = null;
            switch (std & StdMask)
            {
                case StdYear:
                    if (value.Length < 2) { ok = false; break; }
                    ok = Atoi(value[..2], out year);
                    value = value[2..];
                    if (ok) year += year >= 69 ? 1900 : 2000;
                    break;
                case StdLongYear:
                    if (value.Length < 4 || !IsDigit(value, 0)) { ok = false; break; }
                    ok = Atoi(value[..4], out year);
                    value = value[4..];
                    break;
                case StdMonth:
                    ok = Lookup(ShortMonthNames, ref value, out month);
                    month++;
                    break;
                case StdLongMonth:
                    ok = Lookup(LongMonthNames, ref value, out month);
                    month++;
                    break;
                case StdNumMonth or StdZeroMonth:
                    ok = GetNum(ref value, std == StdZeroMonth, out month);
                    if (ok && month is <= 0 or > 12) (range, rangeName) = (true, "month");
                    break;
                case StdWeekDay:
                    ok = Lookup(ShortDayNames, ref value, out _);
                    break;
                case StdLongWeekDay:
                    ok = Lookup(LongDayNames, ref value, out _);
                    break;
                case StdDay or StdUnderDay or StdZeroDay:
                    if (std == StdUnderDay && value.Length > 0 && value[0] == ' ') value = value[1..];
                    ok = GetNum(ref value, std == StdZeroDay, out day);
                    break;
                case StdUnderYearDay or StdZeroYearDay:
                    for (var i = 0; i < 2; i++)
                        if (std == StdUnderYearDay && value.Length > 0 && value[0] == ' ') value = value[1..];
                    ok = GetNum3(ref value, std == StdZeroYearDay, out yday);
                    break;
                case StdHour:
                    ok = GetNum(ref value, false, out hour);
                    if (hour is < 0 or >= 24) (range, rangeName) = (true, "hour");
                    break;
                case StdHour12 or StdZeroHour12:
                    ok = GetNum(ref value, std == StdZeroHour12, out hour);
                    if (hour is < 0 or > 12) (range, rangeName) = (true, "hour");
                    break;
                case StdMinute or StdZeroMinute:
                    ok = GetNum(ref value, std == StdZeroMinute, out min);
                    if (min is < 0 or >= 60) (range, rangeName) = (true, "minute");
                    break;
                case StdSecond or StdZeroSecond:
                    ok = GetNum(ref value, std == StdZeroSecond, out sec);
                    if (!ok) break;
                    if (sec is < 0 or >= 60) { (range, rangeName) = (true, "second"); break; }
                    // A fractional second in the value but not in the layout is read too.
                    if (value.Length >= 2 && CommaOrPeriod(value[0]) && IsDigit(value, 1))
                    {
                        var next = NextStdChunk(layout).Std & StdMask;
                        if (next is StdFracSecond0 or StdFracSecond9) break;
                        var n = 2;
                        while (n < value.Length && IsDigit(value, n)) n++;
                        ok = ParseNanoseconds(value, n, out nsec, ref range);
                        value = value[n..];
                    }
                    break;
                case StdPM:
                    if (value.Length < 2) { ok = false; break; }
                    switch (value[..2]) { case "PM": pmSet = true; break; case "AM": amSet = true; break; default: ok = false; break; }
                    value = value[2..];
                    break;
                case Stdpm:
                    if (value.Length < 2) { ok = false; break; }
                    switch (value[..2]) { case "pm": pmSet = true; break; case "am": amSet = true; break; default: ok = false; break; }
                    value = value[2..];
                    break;
                case StdISO8601TZ or StdISO8601ShortTZ or StdISO8601ColonTZ or StdISO8601SecondsTZ or StdISO8601ColonSecondsTZ
                    when value.Length >= 1 && value[0] == 'Z':
                    value = value[1..];
                    utcZone = true;
                    break;
                case StdISO8601TZ or StdISO8601ShortTZ or StdISO8601ColonTZ or StdISO8601SecondsTZ or StdISO8601ColonSecondsTZ
                    or StdNumTZ or StdNumShortTZ or StdNumColonTZ or StdNumSecondsTz or StdNumColonSecondsTZ:
                {
                    var kind = std & StdMask;
                    string sign, hh, mm, ss;
                    if (kind is StdISO8601ColonTZ or StdNumColonTZ)
                    {
                        if (value.Length < 6 || value[3] != ':') { ok = false; break; }
                        (sign, hh, mm, ss, value) = (value[..1], value[1..3], value[4..6], "00", value[6..]);
                    }
                    else if (kind is StdNumShortTZ or StdISO8601ShortTZ)
                    {
                        if (value.Length < 3) { ok = false; break; }
                        (sign, hh, mm, ss, value) = (value[..1], value[1..3], "00", "00", value[3..]);
                    }
                    else if (kind is StdISO8601ColonSecondsTZ or StdNumColonSecondsTZ)
                    {
                        if (value.Length < 9 || value[3] != ':' || value[6] != ':') { ok = false; break; }
                        (sign, hh, mm, ss, value) = (value[..1], value[1..3], value[4..6], value[7..9], value[9..]);
                    }
                    else if (kind is StdISO8601SecondsTZ or StdNumSecondsTz)
                    {
                        if (value.Length < 7) { ok = false; break; }
                        (sign, hh, mm, ss, value) = (value[..1], value[1..3], value[3..5], value[5..7], value[7..]);
                    }
                    else
                    {
                        if (value.Length < 5) { ok = false; break; }
                        (sign, hh, mm, ss, value) = (value[..1], value[1..3], value[3..5], "00", value[5..]);
                    }
                    int hr = 0, mi = 0, se = 0;
                    ok = GetNumFixed(hh, out hr) && GetNumFixed(mm, out mi) && GetNumFixed(ss, out se);
                    if (hr > 24) (range, rangeName) = (true, "time zone offset hour");
                    if (mi > 60) (range, rangeName) = (true, "time zone offset minute");
                    if (se > 60) (range, rangeName) = (true, "time zone offset second");
                    zoneOffset = (hr * 60 + mi) * 60 + se;
                    if (sign[0] == '-') zoneOffset = -zoneOffset;
                    else if (sign[0] != '+') ok = false;
                    break;
                }
                case StdTZ:
                    if (value.Length >= 3 && value[..3] == "UTC")
                    {
                        utcZone = true;
                        value = value[3..];
                        break;
                    }
                    var zl = ParseTimeZone(value);
                    if (zl <= 0) { ok = false; break; }
                    zoneName = value[..zl];
                    value = value[zl..];
                    break;
                case StdFracSecond0:
                {
                    var ndigit = 1 + ((std >> StdArgShift) & 0xfff);
                    if (value.Length < ndigit) { ok = false; break; }
                    ok = ParseNanoseconds(value, ndigit, out nsec, ref range);
                    value = value[ndigit..];
                    break;
                }
                case StdFracSecond9:
                {
                    if (value.Length < 2 || !CommaOrPeriod(value[0]) || value[1] is < '0' or > '9') break; // omitted
                    var i = 0;
                    while (i + 1 < value.Length && value[i + 1] is >= '0' and <= '9') i++;
                    ok = ParseNanoseconds(value, 1 + i, out nsec, ref range);
                    value = value[(1 + i)..];
                    break;
                }
            }
            if (range)
            {
                error = ParseError(alayout, avalue, stdstr, value, ": " + (rangeName ?? "fractional second") + " out of range");
                return false;
            }
            if (!ok)
            {
                error = ParseError(alayout, avalue, stdstr, hold, "");
                return false;
            }
        }

        bool Finish(out GoInstant result)
        {
            result = GoInstant.Zero;
            if (pmSet && hour < 12) hour += 12;
            else if (amSet && hour == 12) hour = 0;

            if (yday >= 0)
            {
                int d = 0, m = 0;
                if (IsLeap(year))
                {
                    if (yday == 31 + 29) { m = 2; d = 29; }
                    else if (yday > 31 + 29) yday--;
                }
                if (yday is < 1 or > 365) return Fail(": day-of-year out of range");
                if (m == 0)
                {
                    m = (yday - 1) / 31 + 1;
                    if (DaysBefore(m + 1) < yday) m++;
                    d = yday - DaysBefore(m);
                }
                if (month >= 0 && month != m) return Fail(": day-of-year does not match month");
                month = m;
                if (day >= 0 && day != d) return Fail(": day-of-year does not match day");
                day = d;
            }
            else
            {
                if (month < 0) month = 1;
                if (day < 0) day = 1;
            }
            if (day < 1 || day > DaysIn(month, year)) return Fail(": day out of range");

            var wall = DaysFromCivil(year, month, day) * 86400 + hour * 3600L + min * 60L + sec;
            var offset = keepZone && !utcZone && zoneOffset != -1 ? zoneOffset : 0;
            result = new GoInstant(wall - offset, nsec);
            return true;
        }

        bool Fail(string message)
        {
            failText = ParseError(alayout, avalue, "", value, message);
            return false;
        }
    }

    /// <summary>Go's Time.AppendFormat (time/format.go's appendFormat) of <paramref name="t"/> in its own zone.</summary>
    internal static void AppendFormat(StringBuilder b, GoTime t, string layout)
    {
        var name = t.Zone;
        var offset = t.Offset;
        var abs = t.Instant.Sec + offset;
        var days = Math.DivRem(abs, 86400, out var secOfDay);
        if (secOfDay < 0) { secOfDay += 86400; days--; }
        long year = 0;
        int month = 0, day = 0, yday = -1, hour = -1, min = 0, sec = 0;
        var haveDate = false;
        while (layout.Length > 0)
        {
            var (prefix, std, suffix) = NextStdChunk(layout);
            b.Append(prefix);
            if (std == 0) break;
            layout = suffix;
            if (!haveDate && (std & StdNeedDate) != 0)
            {
                (year, month, day) = CivilFromDays(days);
                haveDate = true;
            }
            if (yday < 0 && (std & StdNeedYday) != 0)
            {
                var (y, _, _) = CivilFromDays(days);
                yday = (int)(days - DaysFromCivil(y, 1, 1)) + 1;
            }
            if (hour < 0 && (std & StdNeedClock) != 0)
            {
                hour = (int)(secOfDay / 3600);
                min = (int)(secOfDay / 60 % 60);
                sec = (int)(secOfDay % 60);
            }
            switch (std & StdMask)
            {
                case StdYear: AppendInt(b, Math.Abs(year) % 100, 2); break;
                case StdLongYear: AppendInt(b, year, 4); break;
                case StdMonth: b.Append(LongMonthNames[month - 1], 0, 3); break;
                case StdLongMonth: b.Append(LongMonthNames[month - 1]); break;
                case StdNumMonth: AppendInt(b, month, 0); break;
                case StdZeroMonth: AppendInt(b, month, 2); break;
                case StdWeekDay: b.Append(LongDayNames[Weekday(days)], 0, 3); break;
                case StdLongWeekDay: b.Append(LongDayNames[Weekday(days)]); break;
                case StdDay: AppendInt(b, day, 0); break;
                case StdUnderDay:
                    if (day < 10) b.Append(' ');
                    AppendInt(b, day, 0);
                    break;
                case StdZeroDay: AppendInt(b, day, 2); break;
                case StdUnderYearDay:
                    if (yday < 100)
                    {
                        b.Append(' ');
                        if (yday < 10) b.Append(' ');
                    }
                    AppendInt(b, yday, 0);
                    break;
                case StdZeroYearDay: AppendInt(b, yday, 3); break;
                case StdHour: AppendInt(b, hour, 2); break;
                case StdHour12: AppendInt(b, hour % 12 == 0 ? 12 : hour % 12, 0); break;
                case StdZeroHour12: AppendInt(b, hour % 12 == 0 ? 12 : hour % 12, 2); break;
                case StdMinute: AppendInt(b, min, 0); break;
                case StdZeroMinute: AppendInt(b, min, 2); break;
                case StdSecond: AppendInt(b, sec, 0); break;
                case StdZeroSecond: AppendInt(b, sec, 2); break;
                case StdPM: b.Append(hour >= 12 ? "PM" : "AM"); break;
                case Stdpm: b.Append(hour >= 12 ? "pm" : "am"); break;
                case StdISO8601TZ or StdISO8601ColonTZ or StdISO8601SecondsTZ or StdISO8601ShortTZ or StdISO8601ColonSecondsTZ
                    or StdNumTZ or StdNumColonTZ or StdNumSecondsTz or StdNumShortTZ or StdNumColonSecondsTZ:
                {
                    if (offset == 0 && std is StdISO8601TZ or StdISO8601ColonTZ or StdISO8601SecondsTZ or StdISO8601ShortTZ or StdISO8601ColonSecondsTZ)
                    {
                        b.Append('Z');
                        break;
                    }
                    var zone = offset / 60;
                    var absoffset = offset;
                    if (zone < 0)
                    {
                        b.Append('-');
                        zone = -zone;
                        absoffset = -absoffset;
                    }
                    else b.Append('+');
                    AppendInt(b, zone / 60, 2);
                    if (std is StdISO8601ColonTZ or StdNumColonTZ or StdISO8601ColonSecondsTZ or StdNumColonSecondsTZ) b.Append(':');
                    if (std is not (StdNumShortTZ or StdISO8601ShortTZ)) AppendInt(b, zone % 60, 2);
                    if (std is StdISO8601SecondsTZ or StdNumSecondsTz or StdNumColonSecondsTZ or StdISO8601ColonSecondsTZ)
                    {
                        if (std is StdNumColonSecondsTZ or StdISO8601ColonSecondsTZ) b.Append(':');
                        AppendInt(b, absoffset % 60, 2);
                    }
                    break;
                }
                case StdTZ:
                {
                    if (name.Length > 0)
                    {
                        b.Append(name);
                        break;
                    }
                    var zone = offset / 60;
                    if (zone < 0)
                    {
                        b.Append('-');
                        zone = -zone;
                    }
                    else b.Append('+');
                    AppendInt(b, zone / 60, 2);
                    AppendInt(b, zone % 60, 2);
                    break;
                }
                case StdFracSecond0 or StdFracSecond9:
                    AppendNano(b, t.Instant.Nsec, std);
                    break;
            }
        }
    }

    /// <summary>The weekday (Sunday = 0) of a day counted from 1970-01-01, a Thursday.</summary>
    internal static int Weekday(long days)
    {
        var w = (days + 4) % 7;
        return (int)(w < 0 ? w + 7 : w);
    }

    /// <summary>The English month name, Go's Month.String() (with Go's %!Month(n) for a bad one).</summary>
    internal static string MonthName(long month) => month is >= 1 and <= 12 ? LongMonthNames[month - 1] : "%!Month(" + month.ToString(CultureInfo.InvariantCulture) + ")";

    /// <summary>The English day name, Go's Weekday.String() (with Go's %!Weekday(n) for a bad one).</summary>
    internal static string DayName(long day) => day is >= 0 and <= 6 ? LongDayNames[day] : "%!Weekday(" + day.ToString(CultureInfo.InvariantCulture) + ")";

    // time's appendInt: a minus sign, then the digits zero-padded to the width
    static void AppendInt(StringBuilder b, long x, int width)
    {
        var u = (ulong)x;
        if (x < 0)
        {
            b.Append('-');
            u = (ulong)(-x);
        }
        var digits = u.ToString(CultureInfo.InvariantCulture);
        for (var pad = width - digits.Length; pad > 0; pad--) b.Append('0');
        b.Append(digits);
    }

    static void AppendNano(StringBuilder b, int nanosec, int std)
    {
        var trim = (std & StdMask) == StdFracSecond9;
        var n = (std >> StdArgShift) & 0xfff;
        if (trim && (n == 0 || nanosec == 0)) return;
        var dot = (std >> StdSeparatorShift) == 0 ? '.' : ',';
        var start = b.Length;
        b.Append(dot);
        AppendInt(b, nanosec, 9);
        if (n < 9) b.Length -= 9 - n;
        if (trim)
        {
            while (b.Length > start && b[^1] == '0') b.Length--;
            if (b.Length > start && b[^1] == dot) b.Length--;
        }
    }

    private static (string Prefix, int Std, string Suffix) NextStdChunk(string layout)
    {
        for (var i = 0; i < layout.Length; i++)
        {
            switch (layout[i])
            {
                case 'J':
                    if (At(layout, i, "Jan"))
                    {
                        if (At(layout, i, "January")) return (layout[..i], StdLongMonth, layout[(i + 7)..]);
                        if (!StartsWithLowerCase(layout, i + 3)) return (layout[..i], StdMonth, layout[(i + 3)..]);
                    }
                    break;
                case 'M':
                    if (layout.Length >= i + 3)
                    {
                        if (At(layout, i, "Mon"))
                        {
                            if (At(layout, i, "Monday")) return (layout[..i], StdLongWeekDay, layout[(i + 6)..]);
                            if (!StartsWithLowerCase(layout, i + 3)) return (layout[..i], StdWeekDay, layout[(i + 3)..]);
                        }
                        if (At(layout, i, "MST")) return (layout[..i], StdTZ, layout[(i + 3)..]);
                    }
                    break;
                case '0':
                    if (layout.Length >= i + 2 && layout[i + 1] is >= '1' and <= '6') return (layout[..i], Std0x[layout[i + 1] - '1'], layout[(i + 2)..]);
                    if (layout.Length >= i + 3 && layout[i + 1] == '0' && layout[i + 2] == '2') return (layout[..i], StdZeroYearDay, layout[(i + 3)..]);
                    break;
                case '1':
                    if (layout.Length >= i + 2 && layout[i + 1] == '5') return (layout[..i], StdHour, layout[(i + 2)..]);
                    return (layout[..i], StdNumMonth, layout[(i + 1)..]);
                case '2':
                    if (At(layout, i, "2006")) return (layout[..i], StdLongYear, layout[(i + 4)..]);
                    return (layout[..i], StdDay, layout[(i + 1)..]);
                case '_':
                    if (layout.Length >= i + 2 && layout[i + 1] == '2')
                    {
                        if (At(layout, i + 1, "2006")) return (layout[..(i + 1)], StdLongYear, layout[(i + 5)..]);
                        return (layout[..i], StdUnderDay, layout[(i + 2)..]);
                    }
                    if (layout.Length >= i + 3 && layout[i + 1] == '_' && layout[i + 2] == '2') return (layout[..i], StdUnderYearDay, layout[(i + 3)..]);
                    break;
                case '3': return (layout[..i], StdHour12, layout[(i + 1)..]);
                case '4': return (layout[..i], StdMinute, layout[(i + 1)..]);
                case '5': return (layout[..i], StdSecond, layout[(i + 1)..]);
                case 'P':
                    if (layout.Length >= i + 2 && layout[i + 1] == 'M') return (layout[..i], StdPM, layout[(i + 2)..]);
                    break;
                case 'p':
                    if (layout.Length >= i + 2 && layout[i + 1] == 'm') return (layout[..i], Stdpm, layout[(i + 2)..]);
                    break;
                case '-':
                    if (At(layout, i, "-070000")) return (layout[..i], StdNumSecondsTz, layout[(i + 7)..]);
                    if (At(layout, i, "-07:00:00")) return (layout[..i], StdNumColonSecondsTZ, layout[(i + 9)..]);
                    if (At(layout, i, "-0700")) return (layout[..i], StdNumTZ, layout[(i + 5)..]);
                    if (At(layout, i, "-07:00")) return (layout[..i], StdNumColonTZ, layout[(i + 6)..]);
                    if (At(layout, i, "-07")) return (layout[..i], StdNumShortTZ, layout[(i + 3)..]);
                    break;
                case 'Z':
                    if (At(layout, i, "Z070000")) return (layout[..i], StdISO8601SecondsTZ, layout[(i + 7)..]);
                    if (At(layout, i, "Z07:00:00")) return (layout[..i], StdISO8601ColonSecondsTZ, layout[(i + 9)..]);
                    if (At(layout, i, "Z0700")) return (layout[..i], StdISO8601TZ, layout[(i + 5)..]);
                    if (At(layout, i, "Z07:00")) return (layout[..i], StdISO8601ColonTZ, layout[(i + 6)..]);
                    if (At(layout, i, "Z07")) return (layout[..i], StdISO8601ShortTZ, layout[(i + 3)..]);
                    break;
                case '.' or ',':
                    if (i + 1 < layout.Length && layout[i + 1] is '0' or '9')
                    {
                        var ch = layout[i + 1];
                        var j = i + 1;
                        while (j < layout.Length && layout[j] == ch) j++;
                        if (!IsDigit(layout, j))
                        {
                            var code = ch == '9' ? StdFracSecond9 : StdFracSecond0;
                            var std = code | (((j - (i + 1)) & 0xfff) << StdArgShift) | (layout[i] == ',' ? 1 << StdSeparatorShift : 0);
                            return (layout[..i], std, layout[j..]);
                        }
                    }
                    break;
            }
        }
        return (layout, 0, "");
    }

    private static bool At(string s, int i, string what) => s.Length >= i + what.Length && string.CompareOrdinal(s, i, what, 0, what.Length) == 0;

    private static bool StartsWithLowerCase(string s, int i) => i < s.Length && s[i] is >= 'a' and <= 'z';

    private static bool IsDigit(string s, int i) => i < s.Length && s[i] is >= '0' and <= '9';

    private static bool CommaOrPeriod(char c) => c is '.' or ',';

    private static bool Skip(ref string value, string prefix)
    {
        while (prefix.Length > 0)
        {
            if (prefix[0] == ' ')
            {
                if (value.Length > 0 && value[0] != ' ') return false;
                prefix = prefix.TrimStart(' ');
                value = value.TrimStart(' ');
                continue;
            }
            if (value.Length == 0 || value[0] != prefix[0]) return false;
            prefix = prefix[1..];
            value = value[1..];
        }
        return true;
    }

    // Go's match: ASCII letters compared ignoring case.
    private static bool Match(string s1, string s2)
    {
        for (var i = 0; i < s1.Length; i++)
        {
            int c1 = s1[i], c2 = s2[i];
            if (c1 == c2) continue;
            c1 |= 'a' - 'A';
            c2 |= 'a' - 'A';
            if (c1 != c2 || c1 < 'a' || c1 > 'z') return false;
        }
        return true;
    }

    private static bool Lookup(string[] tab, ref string value, out int index)
    {
        for (var i = 0; i < tab.Length; i++)
        {
            if (value.Length >= tab[i].Length && Match(value[..tab[i].Length], tab[i]))
            {
                value = value[tab[i].Length..];
                index = i;
                return true;
            }
        }
        index = -1;
        return false;
    }

    private static bool GetNum(ref string s, bool fix, out int n)
    {
        n = 0;
        if (!IsDigit(s, 0)) return false;
        if (!IsDigit(s, 1))
        {
            if (fix) return false;
            n = s[0] - '0';
            s = s[1..];
            return true;
        }
        n = (s[0] - '0') * 10 + (s[1] - '0');
        s = s[2..];
        return true;
    }

    private static bool GetNumFixed(string s, out int n) => GetNum(ref s, true, out n);

    private static bool GetNum3(ref string s, bool fix, out int n)
    {
        n = 0;
        var i = 0;
        for (; i < 3 && IsDigit(s, i); i++) n = n * 10 + (s[i] - '0');
        if (i == 0 || (fix && i != 3)) return false;
        s = s[i..];
        return true;
    }

    // Go's atoi: an optional sign, then only digits (leadingInt, which refuses more than 2^63).
    private static bool Atoi(string s, out int x)
    {
        x = 0;
        var neg = false;
        if (s.Length > 0 && s[0] is '-' or '+')
        {
            neg = s[0] == '-';
            s = s[1..];
        }
        ulong q = 0;
        var i = 0;
        for (; i < s.Length && s[i] is >= '0' and <= '9'; i++)
        {
            if (q > (1UL << 63) / 10) return false;
            q = q * 10 + (ulong)(s[i] - '0');
            if (q > 1UL << 63) return false;
        }
        if (i < s.Length) return false;
        x = unchecked((int)q);
        if (neg) x = -x;
        return true;
    }

    private static bool ParseNanoseconds(string value, int nbytes, out int ns, ref bool range)
    {
        ns = 0;
        if (!CommaOrPeriod(value[0])) return false;
        if (nbytes > 10)
        {
            value = value[..10];
            nbytes = 10;
        }
        if (!Atoi(value[1..nbytes], out ns)) return false;
        if (ns < 0)
        {
            range = true;
            return true;
        }
        for (var i = 0; i < 10 - nbytes; i++) ns *= 10;
        return true;
    }

    private static int ParseTimeZone(string value)
    {
        if (value.Length < 3) return 0;
        if (value.Length >= 4 && (value[..4] == "ChST" || value[..4] == "MeST")) return 4;
        if (value[..3] == "GMT") return 3 + (value.Length == 3 ? 0 : ParseSignedOffset(value[3..]));
        if (value[0] is '+' or '-') return ParseSignedOffset(value);
        var nUpper = 0;
        for (; nUpper < 6; nUpper++)
            if (nUpper >= value.Length || value[nUpper] is < 'A' or > 'Z') break;
        return nUpper switch
        {
            5 when value[4] == 'T' => 5,
            4 when value[3] == 'T' || value[..4] == "WITA" => 4,
            3 => 3,
            _ => 0,
        };
    }

    private static int ParseSignedOffset(string value)
    {
        if (value[0] is not ('-' or '+')) return 0;
        var i = 1;
        ulong x = 0;
        for (; i < value.Length && value[i] is >= '0' and <= '9'; i++)
        {
            if (x > (1UL << 63) / 10) return 0;
            x = x * 10 + (ulong)(value[i] - '0');
        }
        if (i == 1 || x > 23) return 0;
        return i;
    }

    internal static bool IsLeap(long year) => year % 4 == 0 && (year % 100 != 0 || year % 400 == 0);

    private static readonly int[] DaysBeforeMonth = [0, 31, 59, 90, 120, 151, 181, 212, 243, 273, 304, 334, 365];

    private static int DaysBefore(int month) => DaysBeforeMonth[month - 1];

    internal static int DaysIn(int month, long year) => month == 2 && IsLeap(year) ? 29 : DaysBeforeMonth[month] - DaysBeforeMonth[month - 1];

    // Howard Hinnant's days_from_civil and civil_from_days (proleptic Gregorian, any year).
    internal static long DaysFromCivil(long y, int m, int d)
    {
        y -= m <= 2 ? 1 : 0;
        var era = (y >= 0 ? y : y - 399) / 400;
        var yoe = y - era * 400;
        var doy = (153 * (m + (m > 2 ? -3 : 9)) + 2) / 5 + d - 1;
        var doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
        return era * 146097 + doe - 719468;
    }

    internal static (long Y, int M, int D) CivilFromDays(long z)
    {
        z += 719468;
        var era = (z >= 0 ? z : z - 146096) / 146097;
        var doe = z - era * 146097;
        var yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
        var y = yoe + era * 400;
        var doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
        var mp = (5 * doy + 2) / 153;
        var d = (int)(doy - (153 * mp + 2) / 5 + 1);
        var m = (int)(mp < 10 ? mp + 3 : mp - 9);
        return (y + (m <= 2 ? 1 : 0), m, d);
    }
}
