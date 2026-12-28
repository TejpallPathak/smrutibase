using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using SmrutiBase.GoHttp;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

using static GoStructs;

/// <summary>time.Duration as a script holds it (a number of nanoseconds with Duration's methods).</summary>
internal sealed class GoDurationValue(long ns) : IGoNamedNumber
{
    public long Ns { get; } = ns;
    long IGoNamedNumber.Number => Ns;
    string IGoNamedNumber.Text => GoDuration.String(Ns);
    string IGoNamedNumber.GoType => "time.Duration";
}

/// <summary>time.Month (1–12) as a script holds it.</summary>
internal sealed class GoMonthValue(int month) : IGoNamedNumber
{
    public int Month { get; } = month;
    long IGoNamedNumber.Number => Month;
    string IGoNamedNumber.Text => TimeBinds.MonthName(Month);
    string IGoNamedNumber.GoType => "time.Month";
}

/// <summary>time.Weekday (Sunday = 0) as a script holds it.</summary>
internal sealed class GoWeekdayValue(int day) : IGoNamedNumber
{
    public int Day { get; } = day;
    long IGoNamedNumber.Number => Day;
    string IGoNamedNumber.Text => TimeBinds.DayName(Day);
    string IGoNamedNumber.GoType => "time.Weekday";
}

/// <summary>
/// Go's time values as goja shows them (B9 phase 2 step 4, part 6): a time.Time is an addressable copy with the 47
/// methods of *time.Time sorted by their Go names (so <c>unmarshalJSON</c> and the other decoders change it in place),
/// its String() as its string form and MarshalJSON as its JSON; time.Duration, time.Month and time.Weekday are named
/// number types with their methods; a *time.Location shows only its String method.
/// </summary>
internal static partial class TimeBinds
{
    static readonly string[] MonthNames =
        ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];

    static readonly string[] DayNames = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

    /// <summary>Month.String().</summary>
    public static string MonthName(int m) => m is >= 1 and <= 12 ? MonthNames[m - 1] : "%!Month(" + m + ")";

    /// <summary>Weekday.String().</summary>
    public static string DayName(int d) => d is >= 0 and <= 6 ? DayNames[d] : "%!Weekday(" + d + ")";

    // ---- the types -------------------------------------------------------------------------------------------------

    static GoTime T(object s) => (GoTime)s;

    // *time.Time's methods in Go's name order (GoString before GobDecode, ISOWeek before In, UTC before Unix)
    static readonly GoType TimeType = new("time.Time", [],
    [
        new("add", 1, (vm, s, a) => vm.ToJs(T(s).Add(SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0))))),
        new("addDate", 3, (vm, s, a) => vm.ToJs(T(s).AddDate(
            SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0)), SecurityBinds.GoInt64(vm, JsVm.Arg(a, 1)), SecurityBinds.GoInt64(vm, JsVm.Arg(a, 2))))),
        new("after", 1, (vm, s, a) => JSValue.Bool(T(s).Compare(TimeArg(vm, a, 0)) > 0)),
        new("appendBinary", 1, (vm, s, a) => vm.NewByteSlice([.. SecurityBinds.Bytes(vm, a, 0), .. T(s).MarshalBinary("Time.MarshalBinary")])),
        new("appendFormat", 2, (vm, s, a) =>
            vm.NewByteSlice([.. SecurityBinds.Bytes(vm, a, 0), .. Encoding.UTF8.GetBytes(T(s).Format(JsConvert.String(vm, JsVm.Arg(a, 1))))])),
        new("appendText", 1, (vm, s, a) => vm.NewByteSlice([.. SecurityBinds.Bytes(vm, a, 0), .. Strict(T(s), "Time.AppendText: ")])),
        new("before", 1, (vm, s, a) => JSValue.Bool(T(s).Compare(TimeArg(vm, a, 0)) < 0)),
        new("clock", 0, (vm, s, _) =>
        {
            var (h, m, sec) = T(s).Clock();
            return vm.ToJs(new List<object?> { (long)h, (long)m, (long)sec });
        }),
        new("compare", 1, (vm, s, a) => JSValue.Int32(T(s).Compare(TimeArg(vm, a, 0)))),
        new("date", 0, (vm, s, _) =>
        {
            var (y, m, d) = T(s).Date();
            return vm.ToJs(new List<object?> { y, new GoMonthValue(m), (long)d });
        }),
        new("day", 0, (vm, s, _) => JSValue.Int32(T(s).Date().Day)),
        new("equal", 1, (vm, s, a) => JSValue.Bool(T(s).Instant == TimeArg(vm, a, 0).Instant)),
        new("format", 1, (vm, s, a) => vm.NewString(T(s).Format(JsConvert.String(vm, JsVm.Arg(a, 0))))),
        new("goString", 0, (vm, s, _) => vm.NewString(T(s).GoStringText())),
        new("gobDecode", 1, (vm, s, a) =>
        {
            Set(s, GoTime.UnmarshalBinary(SecurityBinds.Bytes(vm, a, 0)));
            return JSValue.Undefined;
        }),
        new("gobEncode", 0, (vm, s, _) => vm.NewByteSlice(T(s).MarshalBinary("Time.MarshalBinary"))),
        new("hour", 0, (vm, s, _) => JSValue.Int32(T(s).Clock().Hour)),
        new("isoWeek", 0, (vm, s, _) =>
        {
            var (y, w) = T(s).IsoWeek();
            return vm.ToJs(new List<object?> { y, (long)w });
        }),
        new("in", 1, (vm, s, a) => vm.ToJs(GoTime.In(T(s).Instant, LocationArg(vm, a, 0)))),
        new("isDST", 0, (vm, s, _) => JSValue.Bool(T(s).IsDst)),
        new("isZero", 0, (vm, s, _) => JSValue.Bool(T(s).IsZero)),
        new("local", 0, (vm, s, _) => vm.ToJs(GoTime.Local(T(s).Instant))),
        new("location", 0, (vm, s, _) => vm.ToJs(T(s).Loc)),
        new("marshalBinary", 0, (vm, s, _) => vm.NewByteSlice(T(s).MarshalBinary("Time.MarshalBinary"))),
        new("marshalJSON", 0, (vm, s, _) => vm.NewByteSlice(Encoding.UTF8.GetBytes(MarshalJson(T(s))))),
        new("marshalText", 0, (vm, s, _) => vm.NewByteSlice(Strict(T(s), "Time.MarshalText: "))),
        new("minute", 0, (vm, s, _) => JSValue.Int32(T(s).Clock().Minute)),
        new("month", 0, (vm, s, _) => vm.ToJs(new GoMonthValue(T(s).Date().Month))),
        new("nanosecond", 0, (vm, s, _) => JSValue.Int32(T(s).Instant.Nsec)),
        new("round", 1, (vm, s, a) => vm.ToJs(T(s).Round(SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0))))),
        new("second", 0, (vm, s, _) => JSValue.Int32(T(s).Clock().Second)),
        new("string", 0, (vm, s, _) => vm.NewString(T(s).ToString())),
        new("sub", 1, (vm, s, a) => vm.ToJs(new GoDurationValue(T(s).Sub(TimeArg(vm, a, 0))))),
        new("truncate", 1, (vm, s, a) => vm.ToJs(T(s).Truncate(SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0))))),
        new("utc", 0, (vm, s, _) => vm.ToJs(GoTime.Utc(T(s).Instant))),
        new("unix", 0, (vm, s, _) => vm.ToJs(T(s).Unix)),
        new("unixMicro", 0, (vm, s, _) => vm.ToJs(T(s).UnixMicro)),
        new("unixMilli", 0, (vm, s, _) => vm.ToJs(T(s).UnixMilli)),
        new("unixNano", 0, (vm, s, _) => vm.ToJs(T(s).UnixNano)),
        new("unmarshalBinary", 1, (vm, s, a) =>
        {
            Set(s, GoTime.UnmarshalBinary(SecurityBinds.Bytes(vm, a, 0)));
            return JSValue.Undefined;
        }),
        new("unmarshalJSON", 1, (vm, s, a) =>
        {
            var data = SecurityBinds.Bytes(vm, a, 0);
            if (data.AsSpan().SequenceEqual("null"u8)) return JSValue.Undefined;
            if (data.Length < 2 || data[0] != '"' || data[^1] != '"') throw new GoNetError("Time.UnmarshalJSON: input is not a JSON string");
            Set(s, ParseInto(s, data[1..^1]));
            return JSValue.Undefined;
        }),
        new("unmarshalText", 1, (vm, s, a) =>
        {
            Set(s, ParseInto(s, SecurityBinds.Bytes(vm, a, 0)));
            return JSValue.Undefined;
        }),
        new("weekday", 0, (vm, s, _) => vm.ToJs(new GoWeekdayValue(T(s).Weekday()))),
        new("year", 0, (vm, s, _) => vm.ToJs(T(s).Date().Year)),
        new("yearDay", 0, (vm, s, _) => JSValue.Int32(T(s).YearDay())),
        new("zone", 0, (vm, s, _) =>
        {
            var t = T(s);
            var (name, offset, _) = t.Loc.Lookup(t.Instant);
            return vm.ToJs(new List<object?> { name, (long)offset });
        }),
        new("zoneBounds", 0, (vm, s, _) =>
        {
            var (start, end) = T(s).ZoneBounds();
            return vm.ToJs(new List<object?> { start, end });
        }),
    ]);

    // time.Duration
    static readonly GoType DurationType = new("time.Duration", [],
    [
        new("abs", 0, (vm, s, _) => vm.ToJs(new GoDurationValue(GoDuration.Abs(D(s))))),
        new("hours", 0, (_, s, _) => JSValue.Number(GoDuration.Hours(D(s)))),
        new("microseconds", 0, (vm, s, _) => vm.ToJs(D(s) / 1000)),
        new("milliseconds", 0, (vm, s, _) => vm.ToJs(D(s) / 1_000_000)),
        new("minutes", 0, (_, s, _) => JSValue.Number(GoDuration.Minutes(D(s)))),
        new("nanoseconds", 0, (vm, s, _) => vm.ToJs(D(s))),
        new("round", 1, (vm, s, a) => vm.ToJs(new GoDurationValue(GoDuration.Round(D(s), SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0)))))),
        new("seconds", 0, (_, s, _) => JSValue.Number(GoDuration.Seconds(D(s)))),
        new("string", 0, (vm, s, _) => vm.NewString(GoDuration.String(D(s)))),
        new("truncate", 1, (vm, s, a) => vm.ToJs(new GoDurationValue(GoDuration.Truncate(D(s), SecurityBinds.GoInt64(vm, JsVm.Arg(a, 0)))))),
    ]);

    static long D(object s) => ((GoDurationValue)s).Ns;

    static readonly GoType MonthType = new("time.Month", [],
    [
        new("string", 0, (vm, s, _) => vm.NewString(MonthName(((GoMonthValue)s).Month))),
    ]);

    static readonly GoType WeekdayType = new("time.Weekday", [],
    [
        new("string", 0, (vm, s, _) => vm.NewString(DayName(((GoWeekdayValue)s).Day))),
    ]);

    static readonly GoType LocationType = new("time.Location", [],
    [
        new("string", 0, (vm, s, _) => vm.NewString(((GoLocation)s).Name)),
    ]);

    internal static readonly JsClass<GoTime> TimeClass = Struct<GoTime>(TimeType)
        .Stringer(t => t.ToString())
        .Json(MarshalJson);

    static readonly JsClass<GoDurationValue> DurationClass = Number<GoDurationValue>(DurationType, d => d.Ns, d => GoDuration.String(d.Ns));
    static readonly JsClass<GoMonthValue> MonthClass = Number<GoMonthValue>(MonthType, m => m.Month, m => MonthName(m.Month));
    static readonly JsClass<GoWeekdayValue> WeekdayClass = Number<GoWeekdayValue>(WeekdayType, d => d.Day, d => DayName(d.Day));
    internal static readonly JsClass<GoLocation> LocationClass = Struct<GoLocation>(LocationType).Stringer(l => l.Name);

    /// <summary>Makes sure the classes above are registered.</summary>
    public static void Init()
    {
        GC.KeepAlive(TimeClass);
        GC.KeepAlive(DurationClass);
        GC.KeepAlive(MonthClass);
        GC.KeepAlive(WeekdayClass);
        GC.KeepAlive(LocationClass);
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    // *t = v: the script's time is an addressable copy, so a decoder changes it in place
    static void Set(object box, GoTime value) => Unsafe.Unbox<GoTime>(box) = value;

    // Time.MarshalJSON: RFC 3339 with nanoseconds in quotes, or Go's error for a year or zone it can't write
    static string MarshalJson(GoTime t)
    {
        try
        {
            return "\"" + t.StrictRfc3339() + "\"";
        }
        catch (GoNetError e)
        {
            throw new GoNetError("Time.MarshalJSON: " + e.GoText);
        }
    }

    // appendTo(b, errPrefix): RFC 3339 with nanoseconds, or Go's error with the method's prefix
    static byte[] Strict(GoTime t, string errPrefix)
    {
        try
        {
            return Encoding.UTF8.GetBytes(t.StrictRfc3339());
        }
        catch (GoNetError e)
        {
            throw new GoNetError(errPrefix + e.GoText);
        }
    }

    // UnmarshalJSON and UnmarshalText: on an error the time becomes the zero time
    static GoTime ParseInto(object box, byte[] data)
    {
        try
        {
            return ParseText(Encoding.UTF8.GetString(data));
        }
        catch (GoNetError)
        {
            Set(box, ZeroTime);
            throw;
        }
    }

    /// <summary>
    /// A time.Time from a text, as a form, XML and the time's own UnmarshalText and UnmarshalJSON read it: Go's
    /// parseStrictRFC3339, whose strict checks are switched off in Go (go.dev/issue/54580).
    /// </summary>
    internal static GoTime ParseText(string text) => GoTime.Parse("2006-01-02T15:04:05Z07:00", text);

    /// <summary>A time.Time from a string in JSON as json v2 reads it, which does make those checks.</summary>
    internal static GoTime ParseStrict(byte[] data)
    {
        const string Rfc3339 = "2006-01-02T15:04:05Z07:00";
        var text = Encoding.UTF8.GetString(data);
        var t = GoTime.Parse(Rfc3339, text);
        // the checks the layout can't express (go.dev/issue/54580)
        int Num2(int at) => 10 * (data[at] - '0') + (data[at + 1] - '0');
        if (data.Length > 12 && data[12] == ':') throw ParseError(text, "15", text.Substring(11, 1), "");
        if (data.Length > 19 && data[19] == ',') throw ParseError(text, ".", ",", "");
        if (data[^1] != 'Z' && Num2(data.Length - 5) >= 24) throw ParseError(text, "Z07:00", text[^6..], ": timezone hour out of range");
        if (data[^1] != 'Z' && Num2(data.Length - 2) >= 60) throw ParseError(text, "Z07:00", text[^6..], ": timezone minute out of range");
        return t;
    }

    // time.ParseError.Error() for RFC 3339
    static GoNetError ParseError(string value, string layoutElem, string valueElem, string message) =>
        new(GoStr.FromText(message.Length > 0
            ? "parsing time " + GoDate.Quote(value) + message
            : "parsing time " + GoDate.Quote(value) + " as " + GoDate.Quote("2006-01-02T15:04:05Z07:00") + ": cannot parse " + GoDate.Quote(valueElem) + " as " + GoDate.Quote(layoutElem)));

    // The texts of a JavaScript Date that QuickJS-ng writes in another way than goja, with goja's layouts (its date.go)
    static readonly (string Name, string Layout)[] DateTexts =
    [
        ("toString", "Mon Jan 02 2006 15:04:05 GMT-0700 (MST)"), ("toTimeString", "15:04:05 GMT-0700 (MST)"),
        ("toLocaleString", "01/02/2006, 15:04:05"), ("toLocaleTimeString", "15:04:05"),
    ];

    /// <summary>Gives Date's texts the zone's name and a clock of 24 hours, as they have in PocketBase's scripts.</summary>
    internal static void BindDate(JsRuntime rt)
    {
        var vm = rt.Vm;
        var date = rt.GetGlobal("Date");
        var proto = vm.Get(date, "prototype");
        vm.Free(date);
        foreach (var (name, layout) in DateTexts)
            vm.Define(proto, name, vm.NewFunction(name, 0, (v, th, _) =>
            {
                if (!v.IsDate(th)) throw new JsErrorException(JsErrorKind.TypeError, "Method Date.prototype." + name + " is called on incompatible receiver " + SecurityBinds.GoString(v, th));
                var ms = v.ToNumber(th);
                if (!double.IsFinite(ms)) return v.NewString("Invalid Date");
                var sec = (long)Math.Floor(ms / 1000);
                return v.NewString(GoTime.Local(new GoInstant(sec, (int)(ms - sec * 1000.0) * 1_000_000)).Format(layout));
            }), enumerable: false);
        vm.Free(proto);
    }

    /// <summary>A time.Time parameter as goja converts one (<see cref="TryTime"/>); what is no time is a TypeError.</summary>
    public static GoTime TimeArg(JsVm vm, ReadOnlySpan<JSValue> a, int index) =>
        TryTime(vm, JsVm.Arg(a, index), ZeroTime, out var error) ?? throw SecurityBinds.Param(index, error);

    /// <summary>A time.Time field set by a script; a value that is no time is ignored, or refused in strict code.</summary>
    public static void SetTime(JsVm vm, JSValue v, GoTime current, Action<GoTime> set)
    {
        if (Assign(vm, v, current, set) is { } error) FilesystemBinds.Fail(vm, error);
    }

    /// <summary>The same, with goja's words for a value that is no time.</summary>
    internal static string? Assign(JsVm vm, JSValue v, GoTime current, Action<GoTime> set)
    {
        if (TryTime(vm, v, current, out var error) is not { } t) return error;
        set(t);
        return null;
    }

    static GoTime ZeroTime => new(GoInstant.Zero, 0, "UTC", null);

    /// <summary>
    /// A value as goja makes a time.Time of it: a Go time as it is, a JavaScript Date as its local time, a text as Date
    /// reads it, nullish as the zero time. Any other object has none of a time's fields, so <paramref name="current"/>
    /// stays. Null, with goja's words, for the rest.
    /// </summary>
    static GoTime? TryTime(JsVm vm, JSValue v, GoTime current, out string error)
    {
        error = "";
        if (v.IsNullish) return ZeroTime;
        if (vm.GetHost(v) is GoTime t) return t;
        var isText = v.IsString || v.IsSymbol;
        if (!isText && v.IsObject)
        {
            var exported = JsConvert.Export(vm, v);
            if (exported is DateTime dt) return GoTime.From(dt);
            isText = exported is string;
            if (!isText) return current;
        }
        var text = SecurityBinds.GoString(vm, v);
        if (isText && ParseDate(vm, text) is { } parsed) return parsed;
        error = "could not convert " + (isText ? "string " : "") + text + " to time.Time";
        return null;
    }

    // goja's dateParse, which is the engine's own Date.parse (both come from QuickJS), with the zone the text names
    static GoTime? ParseDate(JsVm vm, string text)
    {
        double ms;
        var date = vm.Get(vm.Global, "Date");
        var parse = vm.Get(date, "parse");
        var arg = vm.NewString(text);
        try
        {
            var result = vm.Call(parse, date, arg);
            ms = vm.ToNumber(result);
            vm.Free(result);
        }
        finally
        {
            vm.Free(arg);
            vm.Free(parse);
            vm.Free(date);
        }
        if (!double.IsFinite(ms)) return null;
        var utc = DateTime.UnixEpoch.AddMilliseconds(ms);
        if (IsoDate().IsMatch(text)) return new GoTime(GoInstant.From(utc), 0, "", null);
        var zone = ZoneOfDate().Match(text);
        if (!zone.Groups[1].Success && !zone.Groups[2].Success) return GoTime.From(utc.ToLocalTime());
        var offset = 0;
        if (zone.Groups[2].Success)
        {
            offset = (int.Parse(zone.Groups[3].ValueSpan, CultureInfo.InvariantCulture) * 60 + int.Parse(zone.Groups[4].ValueSpan, CultureInfo.InvariantCulture)) * 60;
            if (zone.Groups[2].ValueSpan is "-") offset = -offset;
        }
        return new GoTime(GoInstant.From(utc), offset, "", null);
    }

    [GeneratedRegex(@"\A[0-9]{4}(-[0-9]{2}(-[0-9]{2})?)?\z")]
    private static partial Regex IsoDate();

    [GeneratedRegex(@":[0-9]{2}(?:[.,][0-9]+)?\s*(Z|GMT|UTC)?\s*(?:([+-])([0-9]{2}):?([0-9]{2}))?\s*\z", RegexOptions.IgnoreCase)]
    private static partial Regex ZoneOfDate();

    // a *time.Location parameter: nil makes In panic, as Go's does
    static GoLocation LocationArg(JsVm vm, ReadOnlySpan<JSValue> a, int index)
    {
        var v = JsVm.Arg(a, index);
        if (v.IsNullish) throw new GoPanicException("time: missing Location in call to Time.In");
        if (vm.GetHost(v) is GoLocation l) return l;
        throw SecurityBinds.Param(index, "could not convert " + SecurityBinds.GoString(vm, v) + " to *time.Location");
    }
}
