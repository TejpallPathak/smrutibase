using System.Text;

namespace SmrutiBase;

/// <summary>
/// A time zone read from Go's zone data (time/zoneinfo_read.go and zoneinfo.go, Go 1.27.5): the zones and transitions of
/// a TZif file, and the TZ rule after its last transition. <see cref="Load"/> is time.LoadLocation: the ZONEINFO
/// variable (a folder or an uncompressed zip, such as Go's lib/time/zoneinfo.zip), then the system's zone folders (none
/// on Windows, as for a Go program there).
/// </summary>
internal sealed class GoZoneInfo
{
    const long Alpha = long.MinValue, Omega = long.MaxValue;
    const int Hour = 3600, Day = 86400, MaxFileSize = 10 << 20;

    readonly record struct Zone(string Name, int Offset, bool Dst);

    readonly record struct Transition(long When, byte Index);

    Zone[] _zones = [];
    Transition[] _tx = [];
    string _extend = "";

    /// <summary>The zone in effect at a Unix second (Location.lookup), and the seconds it starts and ends at.</summary>
    public (string Name, int Offset, long Start, long End, bool Dst) Lookup(long sec)
    {
        if (_tx.Length == 0 || sec < _tx[0].When)
        {
            var first = _zones[FirstZone()];
            return (first.Name, first.Offset, Alpha, _tx.Length > 0 ? _tx[0].When : Omega, first.Dst);
        }
        var end = Omega;
        int lo = 0, hi = _tx.Length;
        while (hi - lo > 1)
        {
            var m = (lo + hi) >>> 1;
            if (sec < _tx[m].When) { end = _tx[m].When; hi = m; }
            else lo = m;
        }
        var start = _tx[lo].When;
        // past the last known transition: the rule
        if (lo == _tx.Length - 1 && _extend.Length > 0 && TzSet(_extend, start, sec) is { } ruled) return ruled;
        var zone = _zones[_tx[lo].Index];
        return (zone.Name, zone.Offset, start, end, zone.Dst);
    }

    // lookupFirstZone: the zone before the first transition
    int FirstZone()
    {
        if (!Array.Exists(_tx, t => t.Index == 0)) return 0;
        if (_tx.Length > 0 && _zones[_tx[0].Index].Dst)
            for (var i = _tx[0].Index - 1; i >= 0; i--)
                if (!_zones[i].Dst) return i;
        var std = Array.FindIndex(_zones, z => !z.Dst);
        return std < 0 ? 0 : std;
    }

    // ---- the TZ rule ("EST5EDT,M3.2.0,M11.1.0") ------------------------------------------------------------------------

    enum RuleKind { Julian, DayOfYear, MonthWeekDay }

    record struct Rule(RuleKind Kind, int Day, int Week, int Month, int Time);

    static (string, int, long, long, bool)? TzSet(string s, long lastTxSec, long sec)
    {
        if (!TzName(ref s, out var std) || !TzOffset(ref s, out var stdOffset)) return null;
        // The sign of the offset is the opposite of the one Go uses.
        stdOffset = -stdOffset;
        if (s.Length == 0 || s[0] == ',') return (std, stdOffset, lastTxSec, Omega, false);
        if (!TzName(ref s, out var dst)) return null;
        int dstOffset;
        if (s.Length == 0 || s[0] == ',') dstOffset = stdOffset + Hour;
        else
        {
            if (!TzOffset(ref s, out dstOffset)) return null;
            dstOffset = -dstOffset;
        }
        if (s.Length == 0) s = ",M3.2.0,M11.1.0"; // the default rules
        if (s[0] is not (',' or ';')) return null; // the TZ definition doesn't mention ';' here, but tzcode accepts it
        s = s[1..];
        if (!TzRule(ref s, out var startRule) || s.Length == 0 || s[0] != ',') return null;
        s = s[1..];
        if (!TzRule(ref s, out var endRule) || s.Length > 0) return null;

        var days = Math.DivRem(sec, Day, out var secOfDay);
        if (secOfDay < 0) { secOfDay += Day; days--; }
        var year = GoDate.CivilFromDays(days).Y;
        var ystart = GoDate.DaysFromCivil(year, 1, 1) * Day;
        var ysec = sec - ystart;

        long startSec = RuleTime(year, startRule, stdOffset), endSec = RuleTime(year, endRule, dstOffset);
        var (dstIsDst, stdIsDst) = (true, false);
        // the "daylight saving" season can span the new year (Australia): the two change places
        if (endSec < startSec)
        {
            (startSec, endSec) = (endSec, startSec);
            (std, dst) = (dst, std);
            (stdOffset, dstOffset) = (dstOffset, stdOffset);
            (stdIsDst, dstIsDst) = (dstIsDst, stdIsDst);
        }
        // The start and end are the zone's within this year, as Go gives them ("close enough").
        if (ysec < startSec) return (std, stdOffset, ystart, startSec + ystart, stdIsDst);
        if (ysec >= endSec) return (std, stdOffset, endSec + ystart, ystart + (GoDate.IsLeap(year) ? 366 : 365) * (long)Day, stdIsDst);
        return (dst, dstOffset, startSec + ystart, endSec + ystart, dstIsDst);
    }

    static bool TzName(ref string s, out string name)
    {
        name = "";
        if (s.Length == 0) return false;
        if (s[0] == '<')
        {
            var close = s.IndexOf('>');
            if (close < 0) return false;
            name = s[1..close];
            s = s[(close + 1)..];
            return true;
        }
        var end = s.IndexOfAny(['0', '1', '2', '3', '4', '5', '6', '7', '8', '9', ',', '-', '+']);
        if (end < 0) end = s.Length;
        if (end < 3) return false;
        name = s[..end];
        s = s[end..];
        return true;
    }

    static bool TzOffset(ref string s, out int offset)
    {
        offset = 0;
        if (s.Length == 0) return false;
        var neg = s[0] == '-';
        if (s[0] is '+' or '-') s = s[1..];
        // The TZ definition gives 24 hours at most; tzdata uses up to a week.
        if (!TzNum(ref s, 0, 24 * 7, out var hours)) return false;
        var off = hours * Hour;
        if (s.Length > 0 && s[0] == ':')
        {
            s = s[1..];
            if (!TzNum(ref s, 0, 59, out var mins)) return false;
            off += mins * 60;
            if (s.Length > 0 && s[0] == ':')
            {
                s = s[1..];
                if (!TzNum(ref s, 0, 59, out var secs)) return false;
                off += secs;
            }
        }
        offset = neg ? -off : off;
        return true;
    }

    static bool TzRule(ref string s, out Rule rule)
    {
        rule = default;
        if (s.Length == 0) return false;
        if (s[0] == 'J')
        {
            s = s[1..];
            if (!TzNum(ref s, 1, 365, out var jday)) return false;
            rule = new(RuleKind.Julian, jday, 0, 0, 0);
        }
        else if (s[0] == 'M')
        {
            s = s[1..];
            if (!TzNum(ref s, 1, 12, out var mon) || s.Length == 0 || s[0] != '.') return false;
            s = s[1..];
            if (!TzNum(ref s, 1, 5, out var week) || s.Length == 0 || s[0] != '.') return false;
            s = s[1..];
            if (!TzNum(ref s, 0, 6, out var weekday)) return false;
            rule = new(RuleKind.MonthWeekDay, weekday, week, mon, 0);
        }
        else
        {
            if (!TzNum(ref s, 0, 365, out var day)) return false;
            rule = new(RuleKind.DayOfYear, day, 0, 0, 0);
        }
        var time = 2 * Hour; // 2 am is the default
        if (s.Length > 0 && s[0] == '/')
        {
            s = s[1..];
            if (!TzOffset(ref s, out time)) return false;
        }
        rule.Time = time;
        return true;
    }

    static bool TzNum(ref string s, int min, int max, out int num)
    {
        num = 0;
        var i = 0;
        for (; i < s.Length && s[i] is >= '0' and <= '9'; i++)
        {
            num = num * 10 + (s[i] - '0');
            if (num > max) return false;
        }
        if (i == 0 || num < min) return false;
        s = s[i..];
        return true;
    }

    // tzruleTime: the seconds since the start of the year at which the rule takes effect
    static long RuleTime(long year, Rule r, int off)
    {
        long s = 0;
        switch (r.Kind)
        {
            case RuleKind.Julian:
                s = (r.Day - 1) * (long)Day;
                if (GoDate.IsLeap(year) && r.Day >= 60) s += Day;
                break;
            case RuleKind.DayOfYear:
                s = r.Day * (long)Day;
                break;
            case RuleKind.MonthWeekDay:
                // Zeller's congruence: the weekday of the month's first day
                var m1 = (r.Month + 9) % 12 + 1;
                var yy0 = r.Month <= 2 ? year - 1 : year;
                long yy1 = yy0 / 100, yy2 = yy0 % 100;
                var dow = ((26 * m1 - 2) / 10 + 1 + yy2 + yy2 / 4 + yy1 / 4 - 2 * yy1) % 7;
                if (dow < 0) dow += 7;
                var d = r.Day - dow;
                if (d < 0) d += 7;
                for (var i = 1; i < r.Week && d + 7 < GoDate.DaysIn(r.Month, year); i++) d += 7;
                d += GoDate.DaysFromCivil(year, r.Month, 1) - GoDate.DaysFromCivil(year, 1, 1);
                s = d * Day;
                break;
        }
        return s + r.Time - off;
    }

    // ---- loading -------------------------------------------------------------------------------------------------------

    static readonly string[] s_sources = OperatingSystem.IsWindows()
        ? [] : ["/usr/share/zoneinfo/", "/usr/share/lib/zoneinfo/", "/usr/lib/locale/TZ/", "/etc/zoneinfo"];

    static readonly Lazy<string> s_zoneinfo = new(() => Environment.GetEnvironmentVariable("ZONEINFO") ?? "");
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, GoZoneInfo> s_loaded = new(StringComparer.Ordinal);

    /// <summary>
    /// The zone of this IANA name ("Europe/Sofia") from Go's sources, or null when it isn't found or its data can't be
    /// read. The name is checked as time.LoadLocation checks it. Go reads the file on every call; a zone's data is kept here.
    /// </summary>
    public static GoZoneInfo? Load(string name)
    {
        if (name.Length == 0 || name.Contains("..", StringComparison.Ordinal) || name[0] is '/' or '\\' || name.Contains('\0')) return null;
        if (s_loaded.TryGetValue(name, out var known)) return known;
        foreach (var source in (string[])[s_zoneinfo.Value, .. s_sources])
        {
            if (source.Length == 0) continue;
            try
            {
                var data = source.EndsWith(".zip", StringComparison.Ordinal) && source.Length > 4 ? FromZip(source, name) : FromFolder(source, name);
                if (data is not null && Parse(data) is { } zone) return s_loaded[name] = zone;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { /* the next source */ }
        }
        return null;
    }

    /// <summary>The name Go gives the machine's zone (initLocal): "Local" on Windows; elsewhere TZ decides.</summary>
    internal static string LocalName()
    {
        if (OperatingSystem.IsWindows()) return "Local";
        return LocalName(Environment.GetEnvironmentVariable("TZ"), IsZoneFile, static name => Load(name) is not null);

        static bool IsZoneFile(string path)
        {
            try
            {
                return FromFolder("", path[1..]) is { } data && Parse(data) is not null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }
    }

    /// <summary>initLocal's choice: no TZ is /etc/localtime ("Local"), a path or a zone's name gives its own, and anything that can't be read is UTC.</summary>
    internal static string LocalName(string? tz, Func<string, bool> isZoneFile, Func<string, bool> isZone)
    {
        const string system = "/etc/localtime";
        if (tz is null) return isZoneFile(system) ? "Local" : "UTC";
        if (tz.StartsWith(':')) tz = tz[1..];
        if (tz.StartsWith('/')) return !isZoneFile(tz) ? "UTC" : tz == system ? "Local" : tz;
        return tz.Length > 0 && tz != "UTC" && isZone(tz) ? tz : "UTC";
    }

    static byte[]? FromFolder(string dir, string name)
    {
        var file = new FileInfo(dir + "/" + name);
        return file.Exists && file.Length <= MaxFileSize ? File.ReadAllBytes(file.FullName) : null;
    }

    // loadTzinfoFromZip: an entry of this exact name, stored without compression, found through the central directory
    // (checksums are not looked at); null for a damaged archive.
    static byte[]? FromZip(string zip, string name)
    {
        const uint End = 0x06054b50, Central = 0x02014b50, Local = 0x04034b50;
        using var file = File.OpenHandle(zip);
        var length = RandomAccess.GetLength(file);
        if (ReadAt(length - 22, 22) is not { } end || U32(end, 0) != End) return null;
        if (ReadAt(U32(end, 16), U32(end, 12)) is not { } directory) return null;
        var at = 0;
        for (var i = U16(end, 10); i > 0 && at + 46 <= directory.Length && U32(directory, at) == Central; i--)
        {
            int method = U16(directory, at + 10), nameLength = U16(directory, at + 28);
            uint size = U32(directory, at + 24), offset = U32(directory, at + 42);
            if (at + 46 + nameLength > directory.Length) return null;
            var found = Encoding.UTF8.GetString(directory, at + 46, nameLength) == name;
            at += 46 + nameLength + U16(directory, at + 30) + U16(directory, at + 32);
            if (!found) continue;
            if (method != 0 || size > MaxFileSize) return null;
            if (ReadAt(offset, 30 + nameLength) is not { } head || U32(head, 0) != Local || U16(head, 8) != method || U16(head, 26) != nameLength
                || Encoding.UTF8.GetString(head, 30, nameLength) != name) return null;
            return ReadAt((long)offset + 30 + nameLength + U16(head, 28), size);
        }
        return null;

        byte[]? ReadAt(long offset, long count)
        {
            if (offset < 0 || offset + count > length) return null;
            var buffer = new byte[count];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = RandomAccess.Read(file, buffer.AsSpan(read), offset + read);
                if (n == 0) return null;
                read += n;
            }
            return buffer;
        }

        static int U16(byte[] b, int i) => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i));
        static uint U32(byte[] b, int i) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(i));
    }

    /// <summary>time.LoadLocationFromTZData: a TZif file's 64-bit block when it has one; null for malformed data.</summary>
    static GoZoneInfo? Parse(byte[] data)
    {
        var d = new Reader(data);
        if (!d.Read(4).SequenceEqual("TZif"u8)) return null;
        var head = d.Read(16); // the version, then 15 reserved bytes
        if (d.Failed || head[0] is not (0 or (byte)'2' or (byte)'3')) return null;
        // the six counts: UTC/local indicators, standard/wall indicators, leap seconds, transitions, zones, abbreviation bytes
        const int NUtc = 0, NStd = 1, NLeap = 2, NTime = 3, NZone = 4, NChar = 5;
        var n = new long[6];
        for (var i = 0; i < 6; i++) n[i] = d.Big4();
        if (d.Failed) return null;
        var size = 4;
        if (head[0] > 0)
        {
            // skip the 32-bit block and the second header
            d.Read(n[NTime] * 5 + n[NZone] * 6 + n[NChar] + n[NLeap] * 8 + n[NStd] + n[NUtc] + 20);
            for (var i = 0; i < 6; i++) n[i] = d.Big4();
            if (d.Failed) return null;
            size = 8;
        }
        var times = new Reader(d.Read(n[NTime] * size));
        var indexes = d.Read(n[NTime]);
        var zoneData = new Reader(d.Read(n[NZone] * 6));
        var abbrev = d.Read(n[NChar]);
        d.Read(n[NLeap] * (size + 4) + n[NStd] + n[NUtc]);
        if (d.Failed || n[NZone] == 0) return null;
        var rest = d.Rest();

        var zone = new GoZoneInfo { _zones = new Zone[n[NZone]] };
        if (rest.Length > 2 && rest[0] == '\n' && rest[^1] == '\n') zone._extend = Encoding.UTF8.GetString(rest[1..^1]);
        for (var i = 0; i < zone._zones.Length; i++)
        {
            var offset = (int)zoneData.Big4();
            var flags = zoneData.Read(2);
            if (zoneData.Failed || flags[1] >= abbrev.Length) return null;
            var text = abbrev[flags[1]..];
            var end = text.IndexOf((byte)0);
            zone._zones[i] = new(Encoding.UTF8.GetString(end < 0 ? text : text[..end]), offset, flags[0] != 0);
        }
        zone._tx = new Transition[Math.Max(n[NTime], 1)];
        if (n[NTime] == 0) zone._tx[0] = new(Alpha, 0); // the zone always applies
        for (var i = 0; i < n[NTime]; i++)
        {
            var when = size == 8 ? (times.Big4() << 32) | times.Big4() : (int)times.Big4();
            if (indexes[i] >= zone._zones.Length) return null;
            zone._tx[i] = new(when, indexes[i]);
        }
        return zone;
    }

    // Big-endian reads; reading past the end fails and gives nothing.
    ref struct Reader(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> _data = data;

        public bool Failed { get; private set; }

        public ReadOnlySpan<byte> Read(long count)
        {
            if (count > _data.Length)
            {
                Failed = true;
                _data = default;
                return default;
            }
            var r = _data[..(int)count];
            _data = _data[(int)count..];
            return r;
        }

        public long Big4() => Read(4) is { Length: 4 } b ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(b) : 0;

        public readonly ReadOnlySpan<byte> Rest() => _data;
    }
}
