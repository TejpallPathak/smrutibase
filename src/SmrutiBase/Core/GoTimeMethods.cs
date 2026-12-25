using System.Globalization;
using System.Text;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>
/// Go's *time.Location as far as SmrutiBase meets one: UTC, Local (the machine's zone, as <see cref="GoZone"/> names
/// it) and a fixed zone (time.FixedZone, made by parsing an offset the local zone doesn't have). Compared by
/// reference, as Go compares *Location values.
/// </summary>
internal sealed class GoLocation
{
    GoLocation(string name, int offset, int kind)
    {
        Name = name;
        FixedOffset = offset;
        Kind = kind;
    }

    public static readonly GoLocation Utc = new("UTC", 0, 0);

    /// <summary>time.Local. Its name is "Local", but on Unix a TZ variable gives it another (<see cref="GoZoneInfo.LocalName()"/>).</summary>
    public static readonly GoLocation Local = new(GoZoneInfo.LocalName(), 0, 1);

    /// <summary>time.FixedZone(name, offset).</summary>
    public static GoLocation Fixed(string name, int offset) => new(name, offset, 2);

    GoZoneInfo? _zone;

    /// <summary>time.LoadLocation: "" and "UTC", "Local", or a zone of the IANA database; null when it isn't found.</summary>
    public static GoLocation? Load(string name) => name switch
    {
        "" or "UTC" => Utc,
        "Local" => Local,
        _ => GoZoneInfo.Load(name) is { } zone ? new GoLocation(name, 0, 3) { _zone = zone } : null,
    };

    /// <summary>The location's name: Go's Location.String().</summary>
    public string Name { get; }

    public int FixedOffset { get; }

    int Kind { get; }

    public bool IsUtc => Kind == 0;

    public bool IsLocal => Kind == 1;

    /// <summary>The zone in effect at <paramref name="t"/>: its abbreviation, offset east of UTC and whether it is daylight saving time.</summary>
    public (string Name, int Offset, bool Dst) Lookup(GoInstant t)
    {
        switch (Kind)
        {
            case 0: return ("UTC", 0, false);
            case 2: return (Name, FixedOffset, false);
            case 3:
                var zone = _zone!.Lookup(t.Sec);
                return (zone.Name, zone.Offset, zone.Dst);
        }
        var (offset, name) = GoZone.LocalAt(t);
        return (name, offset, GoZone.LocalIsDst(t));
    }

    /// <summary>The seconds a loaded zone's offset in effect at <paramref name="t"/> starts and ends at (null: no start or end), or null for the other kinds.</summary>
    public (long? Start, long? End)? Bounds(GoInstant t)
    {
        if (_zone is null) return null;
        var (_, _, start, end, _) = _zone.Lookup(t.Sec);
        return (start == long.MinValue ? null : start, end == long.MaxValue ? null : end);
    }

    /// <summary>Whether a loaded zone's offset in effect at Unix second <paramref name="a"/> still is at <paramref name="b"/>, by the start and end the zone gives.</summary>
    public bool SameStretch(long a, long b)
    {
        if (Kind == 2) return true;
        if (_zone is null) return false;
        var (_, _, start, end, _) = _zone.Lookup(a);
        return b >= start && b < end;
    }

    public override string ToString() => Name;
}

/// <summary>Go's time.Duration methods (time.go), on a count of nanoseconds.</summary>
internal static class GoDuration
{
    public const long Nanosecond = 1, Microsecond = 1000, Millisecond = 1_000_000, Second = 1_000_000_000, Minute = 60 * Second, Hour = 60 * Minute;

    /// <summary>Go's time.ParseDuration ("1h15m30.5s", "-1.5h", "300ms"), with its error texts.</summary>
    public static bool TryParse(string s, out long ns, out string? error)
    {
        ns = 0;
        var orig = s;
        ulong d = 0;
        var neg = false;
        var invalid = "time: invalid duration " + GoDate.Quote(orig);
        error = invalid;
        if (s.Length > 0 && s[0] is '-' or '+')
        {
            neg = s[0] == '-';
            s = s[1..];
        }
        if (s == "0")
        {
            error = null;
            return true;
        }
        if (s.Length == 0) return false;
        const ulong Limit = 1UL << 63;
        while (s.Length > 0)
        {
            if (s[0] != '.' && !char.IsAsciiDigit(s[0])) return false;
            // the digits before the point
            ulong v = 0;
            var i = 0;
            for (; i < s.Length && char.IsAsciiDigit(s[i]); i++)
            {
                if (v > Limit / 10) return false;
                v = v * 10 + (ulong)(s[i] - '0');
                if (v > Limit) return false;
            }
            var pre = i > 0;
            s = s[i..];
            // and after it: digits past what fits are dropped
            ulong f = 0;
            var scale = 1.0;
            var post = false;
            if (s.Length > 0 && s[0] == '.')
            {
                s = s[1..];
                var overflow = false;
                for (i = 0; i < s.Length && char.IsAsciiDigit(s[i]); i++)
                {
                    if (overflow) continue;
                    if (f > (Limit - 1) / 10)
                    {
                        overflow = true;
                        continue;
                    }
                    var y = f * 10 + (ulong)(s[i] - '0');
                    if (y > Limit)
                    {
                        overflow = true;
                        continue;
                    }
                    f = y;
                    scale *= 10;
                }
                post = i > 0;
                s = s[i..];
            }
            if (!pre && !post) return false;
            for (i = 0; i < s.Length && s[i] != '.' && !char.IsAsciiDigit(s[i]);) i++;
            if (i == 0)
            {
                error = "time: missing unit in duration " + GoDate.Quote(orig);
                return false;
            }
            var u = s[..i];
            s = s[i..];
            var unit = (ulong)(u switch { "ns" => Nanosecond, "us" or "µs" or "μs" => Microsecond, "ms" => Millisecond, "s" => Second, "m" => Minute, "h" => Hour, _ => 0 });
            if (unit == 0)
            {
                error = "time: unknown unit " + GoDate.Quote(u) + " in duration " + GoDate.Quote(orig);
                return false;
            }
            if (v > Limit / unit) return false;
            v *= unit;
            if (f > 0)
            {
                v += (ulong)((double)f * ((double)unit / scale));
                if (v > Limit) return false;
            }
            d += v;
            if (d > Limit) return false;
        }
        if (!neg && d > Limit - 1) return false;
        error = null;
        ns = neg ? unchecked(-(long)d) : (long)d;
        return true;
    }

    /// <summary>Duration.String(): "72h3m0.5s", "1.5µs", "0s".</summary>
    public static string String(long d)
    {
        Span<char> buf = stackalloc char[32];
        var w = buf.Length;
        var u = (ulong)d;
        var neg = d < 0;
        if (neg) u = unchecked(0 - u);
        if (u < Second)
        {
            int prec;
            buf[--w] = 's';
            w--;
            if (u == 0)
            {
                buf[w] = '0';
                return new string(buf[w..]);
            }
            if (u < Microsecond)
            {
                prec = 0;
                buf[w] = 'n';
            }
            else if (u < Millisecond)
            {
                prec = 3;
                buf[w] = 'µ';
            }
            else
            {
                prec = 6;
                buf[w] = 'm';
            }
            (w, u) = FmtFrac(buf[..w], u, prec);
            w = FmtInt(buf[..w], u);
        }
        else
        {
            buf[--w] = 's';
            (w, u) = FmtFrac(buf[..w], u, 9);
            w = FmtInt(buf[..w], u % 60);
            u /= 60;
            if (u > 0)
            {
                buf[--w] = 'm';
                w = FmtInt(buf[..w], u % 60);
                u /= 60;
                if (u > 0)
                {
                    buf[--w] = 'h';
                    w = FmtInt(buf[..w], u);
                }
            }
        }
        if (neg) buf[--w] = '-';
        return new string(buf[w..]);
    }

    static (int W, ulong V) FmtFrac(Span<char> buf, ulong v, int prec)
    {
        var w = buf.Length;
        var print = false;
        for (var i = 0; i < prec; i++)
        {
            var digit = v % 10;
            print = print || digit != 0;
            if (print) buf[--w] = (char)('0' + digit);
            v /= 10;
        }
        if (print) buf[--w] = '.';
        return (w, v);
    }

    static int FmtInt(Span<char> buf, ulong v)
    {
        var w = buf.Length;
        if (v == 0) buf[--w] = '0';
        else
        {
            while (v > 0)
            {
                buf[--w] = (char)('0' + v % 10);
                v /= 10;
            }
        }
        return w;
    }

    public static double Seconds(long d) => d / Second + (double)(d % Second) / 1e9;

    public static double Minutes(long d) => d / Minute + (double)(d % Minute) / (60 * 1e9);

    public static double Hours(long d) => d / Hour + (double)(d % Hour) / (60 * 60 * 1e9);

    public static long Truncate(long d, long m) => m <= 0 ? d : d - d % m;

    static bool LessThanHalf(long x, long y) => unchecked((ulong)x + (ulong)x) < (ulong)y;

    public static long Round(long d, long m)
    {
        if (m <= 0) return d;
        var r = d % m;
        if (d < 0)
        {
            r = -r;
            if (LessThanHalf(r, m)) return d + r;
            var d1 = unchecked(d - m + r);
            return d1 < d ? d1 : long.MinValue;
        }
        if (LessThanHalf(r, m)) return d - r;
        var d2 = unchecked(d + m - r);
        return d2 > d ? d2 : long.MaxValue;
    }

    public static long Abs(long d) => d >= 0 ? d : d == long.MinValue ? long.MaxValue : -d;
}

internal readonly partial record struct GoTime
{
    /// <summary>The wall clock's seconds since 1970-01-01 (the instant moved by the offset).</summary>
    long WallSec => Instant.Sec + Offset;

    long Days
    {
        get
        {
            var days = Math.DivRem(WallSec, 86400, out var rest);
            return rest < 0 ? days - 1 : days;
        }
    }

    /// <summary>Date(): the year, month (1–12) and day.</summary>
    public (long Year, int Month, int Day) Date() => GoDate.CivilFromDays(Days);

    /// <summary>Clock(): the hour, minute and second.</summary>
    public (int Hour, int Minute, int Second) Clock()
    {
        var s = WallSec - Days * 86400;
        return ((int)(s / 3600), (int)(s / 60 % 60), (int)(s % 60));
    }

    /// <summary>Weekday(): Sunday = 0.</summary>
    public int Weekday() => GoDate.Weekday(Days);

    /// <summary>YearDay(): 1 to 366.</summary>
    public int YearDay()
    {
        var (y, _, _) = Date();
        return (int)(Days - GoDate.DaysFromCivil(y, 1, 1)) + 1;
    }

    /// <summary>ISOWeek(): the ISO 8601 year and week number.</summary>
    public (long Year, int Week) IsoWeek()
    {
        var wday = Weekday();
        var d = 4 - wday; // to the Thursday of the week (Sunday counts as the week's last day)
        if (d == 4) d = -3;
        var thursday = Days + d;
        var (y, _, _) = GoDate.CivilFromDays(thursday);
        var yday0 = (int)(thursday - GoDate.DaysFromCivil(y, 1, 1));
        return (y, yday0 / 7 + 1);
    }

    public bool IsZero => Instant.IsZero;

    public long Unix => Instant.Sec;

    public long UnixMilli => unchecked(Instant.Sec * 1000 + Instant.Nsec / 1_000_000);

    public long UnixMicro => unchecked(Instant.Sec * 1_000_000 + Instant.Nsec / 1000);

    public long UnixNano => unchecked(Instant.Sec * 1_000_000_000 + Instant.Nsec);

    public bool IsDst => Loc.Lookup(Instant).Dst;

    public GoTime WithInstant(GoInstant t) => In(t, Loc);

    /// <summary>Add(d).</summary>
    public GoTime Add(long d)
    {
        var dsec = d / GoDuration.Second;
        var nsec = Instant.Nsec + (int)(d % GoDuration.Second);
        if (nsec >= 1_000_000_000)
        {
            dsec++;
            nsec -= 1_000_000_000;
        }
        else if (nsec < 0)
        {
            dsec--;
            nsec += 1_000_000_000;
        }
        return WithInstant(new GoInstant(unchecked(Instant.Sec + dsec), nsec));
    }

    static Int128 TotalNanos(GoInstant t) => ((Int128)t.Sec - GoInstant.ZeroSec) * 1_000_000_000 + t.Nsec;

    /// <summary>Sub(u): t - u, saturated at the smallest and largest Duration.</summary>
    public long Sub(GoTime u)
    {
        var d = TotalNanos(Instant) - TotalNanos(u.Instant);
        if (d > long.MaxValue) return long.MaxValue;
        if (d < long.MinValue) return long.MinValue;
        return (long)d;
    }

    /// <summary>Compare(u): -1, 0 or +1.</summary>
    public int Compare(GoTime u) => Instant.CompareTo(u.Instant);

    /// <summary>Truncate(d): rounded down to a multiple of d since the zero time.</summary>
    public GoTime Truncate(long d)
    {
        if (d <= 0) return this;
        return Add(-Remainder(d));
    }

    /// <summary>Round(d): rounded to the nearest multiple of d since the zero time, halves up.</summary>
    public GoTime Round(long d)
    {
        if (d <= 0) return this;
        var r = Remainder(d);
        if (unchecked((ulong)r + (ulong)r) < (ulong)d) return Add(-r);
        return Add(d - r);
    }

    long Remainder(long d) => (long)(TotalNanos(Instant) % d);

    /// <summary>
    /// time.Date: the given wall clock in <paramref name="loc"/>, with out-of-range values carried over (month 13 is
    /// January of the next year); the zone's offset is looked up as Go does around a change of offset.
    /// </summary>
    public static GoTime Date(long year, long month, long day, long hour, long min, long sec, long nsec, GoLocation loc)
    {
        var m = month - 1;
        (year, m) = Norm(year, m, 12);
        (sec, nsec) = Norm(sec, nsec, 1_000_000_000);
        (min, sec) = Norm(min, sec, 60);
        (hour, min) = Norm(hour, min, 60);
        (day, hour) = Norm(day, hour, 24);
        var days = GoDate.DaysFromCivil(year, (int)m + 1, 1) + day - 1;
        var unix = days * 86400 + hour * 3600 + min * 60 + sec;
        var offset = loc.Lookup(new GoInstant(unix, 0)).Offset;
        if (offset != 0)
        {
            // the offset holds when the moment it gives is in the same stretch of the zone
            var utc = unix - offset;
            if (!loc.SameStretch(unix, utc)) offset = loc.Lookup(new GoInstant(utc, 0)).Offset;
            unix -= offset;
        }
        return In(new GoInstant(unix, (int)nsec), loc);
    }

    // time's norm: hi and lo with lo carried into hi, so that 0 <= lo < base
    static (long Hi, long Lo) Norm(long hi, long lo, long @base)
    {
        if (lo < 0)
        {
            var n = (-lo - 1) / @base + 1;
            hi -= n;
            lo += n * @base;
        }
        if (lo >= @base)
        {
            var n = lo / @base;
            hi += n;
            lo -= n * @base;
        }
        return (hi, lo);
    }

    /// <summary>AddDate(years, months, days).</summary>
    public GoTime AddDate(long years, long months, long days)
    {
        var (y, m, d) = Date();
        var (hh, mm, ss) = Clock();
        return Date(y + years, m + months, d + days, hh, mm, ss, Instant.Nsec, Loc);
    }

    /// <summary>Format(layout).</summary>
    public string Format(string layout)
    {
        var sb = new StringBuilder(layout.Length + 10);
        GoDate.AppendFormat(sb, this, layout);
        return sb.ToString();
    }

    /// <summary>Go's String() through Format: "2006-01-02 15:04:05.999999999 -0700 MST".</summary>
    public string GoFormatString() => Format("2006-01-02 15:04:05.999999999 -0700 MST");

    /// <summary>GoString(): "time.Date(2026, time.December, 19, 0, 0, 0, 0, time.UTC)".</summary>
    public string GoStringText()
    {
        var (y, m, d) = Date();
        var (hh, mm, ss) = Clock();
        var sb = new StringBuilder("time.Date(");
        sb.Append(y.ToString(CultureInfo.InvariantCulture)).Append(", time.").Append(GoDate.MonthName(m)).Append(", ")
          .Append(d.ToString(CultureInfo.InvariantCulture)).Append(", ").Append(hh.ToString(CultureInfo.InvariantCulture)).Append(", ")
          .Append(mm.ToString(CultureInfo.InvariantCulture)).Append(", ").Append(ss.ToString(CultureInfo.InvariantCulture)).Append(", ")
          .Append(Instant.Nsec.ToString(CultureInfo.InvariantCulture)).Append(", ");
        if (Loc.IsUtc) sb.Append("time.UTC");
        else if (Loc.IsLocal) sb.Append("time.Local");
        else sb.Append("time.Location(").Append(GoDate.Quote(Loc.Name)).Append(')');
        return sb.Append(')').ToString();
    }

    /// <summary>
    /// appendStrictRFC3339: RFC 3339 with nanoseconds, failing as Go does for a year outside 0–9999 or a zone of 24
    /// hours or more (the error without its method's prefix).
    /// </summary>
    public string StrictRfc3339()
    {
        var text = Format("2006-01-02T15:04:05.999999999Z07:00");
        if (text.Length < 5 || text[4] != '-') throw new GoNetError("year outside of range [0,9999]");
        if (text[^1] != 'Z')
        {
            var c = text[^6];
            var hh = 10 * (text[^5] - '0') + (text[^4] - '0');
            if (c is >= '0' and <= '9' || hh >= 24) throw new GoNetError("timezone hour outside of range [0,23]");
        }
        return text;
    }

    /// <summary>MarshalBinary (and GobEncode, AppendBinary): version, seconds since year 1, nanoseconds, zone offset in minutes.</summary>
    public byte[] MarshalBinary(string method)
    {
        short offsetMin;
        sbyte offsetSec = 0;
        byte version = 1;
        if (Loc.IsUtc) offsetMin = -1;
        else
        {
            var offset = Offset;
            if (offset % 60 != 0)
            {
                version = 2;
                offsetSec = (sbyte)(offset % 60);
            }
            offset /= 60;
            if (offset is < -32768 or -1 or > 32767) throw new GoNetError(method + ": unexpected zone offset");
            offsetMin = (short)offset;
        }
        var sec = Instant.Sec - GoInstant.ZeroSec;
        var nsec = Instant.Nsec;
        var b = new List<byte>(16) { version };
        for (var shift = 56; shift >= 0; shift -= 8) b.Add((byte)(sec >> shift));
        for (var shift = 24; shift >= 0; shift -= 8) b.Add((byte)(nsec >> shift));
        b.Add((byte)(offsetMin >> 8));
        b.Add((byte)offsetMin);
        if (version == 2) b.Add((byte)offsetSec);
        return [.. b];
    }

    /// <summary>UnmarshalBinary (and GobDecode).</summary>
    public static GoTime UnmarshalBinary(ReadOnlySpan<byte> buf)
    {
        if (buf.Length == 0) throw new GoNetError("Time.UnmarshalBinary: no data");
        var version = buf[0];
        if (version is not (1 or 2)) throw new GoNetError("Time.UnmarshalBinary: unsupported version");
        var want = 1 + 8 + 4 + 2 + (version == 2 ? 1 : 0);
        if (buf.Length != want) throw new GoNetError("Time.UnmarshalBinary: invalid length");
        buf = buf[1..];
        long sec = 0;
        for (var i = 0; i < 8; i++) sec = (sec << 8) | buf[i];
        buf = buf[8..];
        var nsec = (buf[0] << 24) | (buf[1] << 16) | (buf[2] << 8) | buf[3];
        buf = buf[4..];
        var offset = (short)((buf[0] << 8) | buf[1]) * 60;
        if (version == 2) offset += buf[2];
        var t = new GoInstant(unchecked(sec + GoInstant.ZeroSec), nsec);
        if (offset == -60) return Utc(t);
        var local = GoZone.LocalAt(t);
        if (offset == local.Offset) return new GoTime(t, local.Offset, local.Name, GoLocation.Local);
        return new GoTime(t, offset, "", GoLocation.Fixed("", offset));
    }

    /// <summary>parseStrictRFC3339, as UnmarshalJSON and UnmarshalText read a time.</summary>
    public static GoTime ParseRfc3339(string text) => Parse("2006-01-02T15:04:05Z07:00", text);

    /// <summary>ZoneBounds(): the start and end of the zone in effect at the time (zero times when it has no start or end).</summary>
    public (GoTime Start, GoTime End) ZoneBounds()
    {
        var zero = new GoTime(GoInstant.Zero, 0, "UTC", GoLocation.Utc);
        if (Loc.Bounds(Instant) is { } bounds)
            return (bounds.Start is { } from ? In(new GoInstant(from, 0), Loc) : zero, bounds.End is { } to ? In(new GoInstant(to, 0), Loc) : zero);
        if (!Loc.IsLocal || !TimeZoneInfo.Local.SupportsDaylightSavingTime) return (zero, zero);
        var here = Loc.Lookup(Instant);
        var start = FindChange(here, -1);
        var end = FindChange(here, +1);
        return (start is { } s ? In(new GoInstant(s, 0), Loc) : zero, end is { } e ? In(new GoInstant(e, 0), Loc) : zero);
    }

    // The nearest second before (-1) or after (+1) the time where the local zone changes, within about a year.
    long? FindChange((string Name, int Offset, bool Dst) here, int direction)
    {
        var loc = Loc;
        bool Same(long sec)
        {
            var z = loc.Lookup(new GoInstant(sec, 0));
            return z.Offset == here.Offset && z.Dst == here.Dst && z.Name == here.Name;
        }
        var inside = Instant.Sec;
        for (var day = 1; day <= 400; day++)
        {
            var probe = Instant.Sec + direction * day * 86400L;
            if (Same(probe))
            {
                inside = probe;
                continue;
            }
            // the change is between inside and probe: the first second of the new zone (or of this one, going back)
            long lo = Math.Min(inside, probe), hi = Math.Max(inside, probe);
            while (hi - lo > 1)
            {
                var mid = lo + (hi - lo) / 2;
                if (Same(mid) == (direction > 0)) lo = mid;
                else hi = mid;
            }
            return hi;
        }
        return null;
    }
}
