using System.Text;

namespace SmrutiBase;

/// <summary>A command-line flag error, with pflag's text ("unknown flag: --nope").</summary>
internal sealed class GoFlagException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>pflag's ErrHelp: "-h" or "--help" where no help flag is defined, which stops the parse.</summary>
internal sealed class GoFlagHelpException() : Exception("pflag: help requested");

/// <summary>Where the command line writes (Go's io.Writer): the console, a buffer, or what a script gave.</summary>
internal abstract class GoWriter
{
    public static readonly GoWriter Stdout = new ConsoleWriter(error: false), Stderr = new ConsoleWriter(error: true);

    /// <summary>PocketBase's nopWrite: drops everything.</summary>
    public static readonly GoWriter Discard = new DiscardWriter();

    public abstract void Write(string text);

    private sealed class ConsoleWriter(bool error) : GoWriter
    {
        public override void Write(string text) => (error ? Console.Error : Console.Out).Write(text);
    }

    private sealed class DiscardWriter : GoWriter
    {
        public override void Write(string text) { }
    }
}

/// <summary>Go's *bytes.Buffer as a writer.</summary>
internal sealed class GoTextBuffer : GoWriter
{
    private readonly StringBuilder _text = new();

    public int Length => _text.Length;

    public override void Write(string text) => _text.Append(text);

    public override string ToString() => _text.ToString();
}

/// <summary>What a flag set does with flags it doesn't know (pflag's ParseErrorsAllowlist, cobra's FParseErrWhitelist).</summary>
internal sealed class GoFlagAllowlist
{
    public bool UnknownFlags { get; set; }

    /// <summary>pflag's UnknownFlagsHandling: 0 an error, 1 skip them, 2 pass them on as arguments.</summary>
    public long UnknownFlagsHandling { get; set; }

    public GoFlagAllowlist Copy() => new() { UnknownFlags = UnknownFlags, UnknownFlagsHandling = UnknownFlagsHandling };
}

/// <summary>pflag's Flag: a flag of a command, shared by every set it was added to.</summary>
internal sealed class GoFlag
{
    public required string Name { get; set; }
    public string Shorthand { get; set; } = "";
    public string Usage { get; set; } = "";
    public required GoFlagValue Value { get; set; }
    /// <summary>The default as the help text shows it.</summary>
    public string DefValue { get; set; } = "";
    /// <summary>Whether the command line (or a script) set it.</summary>
    public bool Changed { get; set; }
    /// <summary>The value when the flag is given without one; empty for a flag that needs a value.</summary>
    public string NoOptDefVal { get; set; } = "";
    public string Deprecated { get; set; } = "";
    public bool Hidden { get; set; }
    public string ShorthandDeprecated { get; set; } = "";
    public Dictionary<string, List<string>>? Annotations { get; set; }

    /// <summary>What completes the flag's value in a shell, once a command registered it (cobra's flagCompletionFunctions).</summary>
    public GoCompletionFunc? Complete { get; set; }
    public bool HasComplete { get; set; }

    // pflag's defaultIsZeroValue
    public bool DefaultIsZero => Array.IndexOf(Value.Kind.ZeroTexts, DefValue) >= 0;
}

/// <summary>
/// A port of spf13/pflag v1.1.0's <c>FlagSet</c>, the version PocketBase 0.43 is built with: <c>Parse</c> ("--name=value",
/// "--name value" (a bool flag takes no value unless written with "="), shorthand groups ("-hv"), "--" ending the
/// flags, "-" as an argument, flags anywhere among the arguments), the lookups, hidden and deprecated flags,
/// annotations, name normalization, and <c>FlagUsages</c> (the flag lines of a help text). Go's errors are thrown as
/// <see cref="GoFlagException"/>, its panics as <see cref="GoPanicException"/>. An error stops the parse; values set
/// before it are kept.
/// </summary>
internal sealed class GoFlagSet(string name)
{
    private readonly Dictionary<string, GoFlag> _formal = new(StringComparer.Ordinal), _actual = new(StringComparer.Ordinal);
    private readonly List<GoFlag> _orderedFormal = [], _orderedActual = [];
    private readonly Dictionary<char, GoFlag> _shorthands = [];
    private Func<GoFlagSet, string, string>? _normalize;
    private GoWriter? _output;
    private bool _interspersed = true;

    public string Name { get; private set; } = name;

    /// <summary>What prints the usage when a set without a help flag gets "--help"; null for pflag's own text.</summary>
    public Action? Usage { get; set; }

    public bool SortFlags { get; set; } = true;
    public GoFlagAllowlist Allowlist { get; set; } = new();
    /// <summary>pflag's older name for the same option.</summary>
    public GoFlagAllowlist Whitelist { get; set; } = new();

    /// <summary>The arguments that aren't flags (pflag's Args()).</summary>
    public List<string> Args { get; private set; } = [];

    /// <summary>How many arguments came before a "--", or -1 without one.</summary>
    public int ArgsLenAtDash { get; private set; } = -1;

    /// <summary>Whether <see cref="Parse"/> was called.</summary>
    public bool Parsed { get; private set; }

    /// <summary>pflag's Init (the error handling is always "continue").</summary>
    public void Init(string name) => (Name, ArgsLenAtDash) = (name, -1);

    public void SetInterspersed(bool interspersed) => _interspersed = interspersed;

    public GoWriter Output => _output ?? GoWriter.Stderr;

    public void SetOutput(GoWriter? output) => _output = output;

    // ---- names ----

    public Func<GoFlagSet, string, string> NormalizeFunc => _normalize ?? ((_, n) => n);

    /// <summary>pflag's SetNormalizeFunc: the flags defined so far get their new names too.</summary>
    public void SetNormalizeFunc(Func<GoFlagSet, string, string>? normalize)
    {
        _normalize = normalize;
        foreach (var (old, flag) in _formal.ToList())
        {
            var name = Normalize(flag.Name);
            if (old == name) continue;
            flag.Name = name;
            _formal.Remove(old);
            _formal[name] = flag;
            if (_actual.Remove(old)) _actual[name] = flag;
        }
    }

    private string Normalize(string name) => NormalizeFunc(this, name);

    // ---- the flags ----

    /// <summary>Defines a flag (pflag's VarPF): the value's text now is its default.</summary>
    public GoFlag Define(GoFlagValue value, string name, string shorthand, string usage)
    {
        var flag = new GoFlag { Name = name, Shorthand = shorthand, Usage = usage, Value = value, DefValue = value.ToString() };
        Add(flag);
        return flag;
    }

    /// <summary>Defines a flag of a kind with a new variable holding <paramref name="value"/> (pflag's StringP, IntP, ...).</summary>
    public GoFlagVar Define(GoFlagKind kind, string name, object? value, string usage, string shorthand = "")
    {
        var variable = new GoFlagVar(kind) { Value = value ?? kind.Zero() };
        Define(new GoFlagValue(variable), name, shorthand, usage);
        return variable;
    }

    /// <summary>pflag's AddFlag.</summary>
    public void Add(GoFlag flag)
    {
        var name = Normalize(flag.Name);
        if (_formal.ContainsKey(name)) throw Panic(Name + " flag redefined: " + flag.Name, "\n");
        flag.Name = name;
        if (flag.NoOptDefVal.Length == 0 && flag.Value.IsBool) flag.NoOptDefVal = "true";
        _formal[name] = flag;
        _orderedFormal.Add(flag);
        if (flag.Shorthand.Length == 0) return;
        if (Encoding.UTF8.GetByteCount(flag.Shorthand) > 1) throw Panic(Go.Quote(flag.Shorthand) + " shorthand is more than one ASCII character");
        var c = flag.Shorthand[0];
        if (_shorthands.TryGetValue(c, out var used))
            throw Panic($"unable to redefine {Go.QuoteRune(c)} shorthand in {Go.Quote(Name)} flagset: it's already used for {Go.Quote(used.Name)} flag");
        _shorthands[c] = flag;
    }

    // pflag prints what it panics with
    private GoPanicException Panic(string message, string end = "")
    {
        Output.Write(message + end);
        return new GoPanicException(message);
    }

    /// <summary>Adds the flags of another set whose names this one doesn't have (pflag's AddFlagSet).</summary>
    public void AddSet(GoFlagSet? other)
    {
        foreach (var flag in other?.All() ?? [])
            if (Lookup(flag.Name) is null) Add(flag);
    }

    /// <summary>Every flag, by name (or as defined, when <see cref="SortFlags"/> is off): pflag's VisitAll.</summary>
    public List<GoFlag> All() => List(_formal, _orderedFormal);

    /// <summary>The flags that were set (pflag's Visit).</summary>
    public List<GoFlag> Visited() => List(_actual, _orderedActual);

    private List<GoFlag> List(Dictionary<string, GoFlag> flags, List<GoFlag> ordered) =>
        SortFlags ? [.. flags.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value)] : [.. ordered];

    public bool HasFlags => _formal.Count > 0;

    public bool HasAvailableFlags => _formal.Values.Any(f => !f.Hidden);

    /// <summary>The flag of that name, or null.</summary>
    public GoFlag? Lookup(string name) => _formal.GetValueOrDefault(Normalize(name));

    public GoFlag? ShorthandLookup(string name)
    {
        if (name.Length == 0) return null;
        return Encoding.UTF8.GetByteCount(name) > 1
            ? throw Panic("can not look up shorthand which is more than one ASCII character: " + Go.Quote(name))
            : _shorthands.GetValueOrDefault(name[0]);
    }

    /// <summary>Whether the flag was given (pflag's Changed).</summary>
    public bool Changed(string name) => Lookup(name)?.Changed == true;

    /// <summary>The number of flags given (pflag's NFlag).</summary>
    public int Given => _actual.Count;

    // the two errors of a flag that isn't there
    private GoFlag Existing(string name) => Lookup(name) ?? throw new GoFlagException($"flag {Go.Quote(name)} does not exist");

    private GoFlag ToChange(string name) => Lookup(name) ?? throw new GoFlagException("no such flag -" + name);

    /// <summary>pflag's getters (GetString, GetInt, ...): the value of a flag of that kind.</summary>
    public object? Get(string name, GoFlagKind kind)
    {
        // GetTime has a text of its own
        var flag = kind == GoFlagKind.Time ? Lookup(name) ?? throw new GoFlagException("flag accessed but not defined: " + name) : Existing(name);
        return flag.Value.Kind == kind ? kind.Read(flag.Value.Var.Value)
            : throw new GoFlagException($"trying to get {kind.Name} value of flag of type {flag.Value.Type}");
    }

    public string GetString(string name) => (string)Get(name, GoFlagKind.String)!;

    public bool GetBool(string name) => (bool)Get(name, GoFlagKind.Bool)!;

    public long GetInt(string name) => (long)Get(name, GoFlagKind.Int)!;

    public IReadOnlyList<string> GetStrings(string name) => ((List<object?>)Get(name, GoFlagKind.StringSlice)!).ConvertAll(x => (string)x!);

    public void MarkDeprecated(string name, string message)
    {
        var flag = Existing(name);
        if (message.Length == 0) throw new GoFlagException($"deprecated message for flag {Go.Quote(name)} must be set");
        flag.Deprecated = message;
        flag.Hidden = true;
    }

    public void MarkShorthandDeprecated(string name, string message)
    {
        var flag = Existing(name);
        flag.ShorthandDeprecated = message.Length == 0 ? throw new GoFlagException($"deprecated message for flag {Go.Quote(name)} must be set") : message;
    }

    public void MarkHidden(string name) => Existing(name).Hidden = true;

    public void SetAnnotation(string name, string key, List<string> values) => (ToChange(name).Annotations ??= new(StringComparer.Ordinal))[key] = values;

    /// <summary>Sets a flag as an argument does (pflag's Set).</summary>
    public void SetValue(string name, string value)
    {
        var flag = ToChange(name);
        try
        {
            flag.Value.Set(value);
        }
        catch (GoFlagCauseException e)
        {
            var shown = flag.Shorthand.Length > 0 && flag.ShorthandDeprecated.Length == 0 ? $"-{flag.Shorthand}, --{flag.Name}" : "--" + flag.Name;
            throw new GoFlagException($"invalid argument {Go.Quote(value)} for {Go.Quote(shown)} flag: {e.Message}", e.InnerException);
        }
        if (!flag.Changed)
        {
            _actual[Normalize(name)] = flag;
            _orderedActual.Add(flag);
            flag.Changed = true;
        }
        if (flag.Deprecated.Length > 0) Output.Write($"Flag --{name} has been deprecated, {flag.Deprecated}\n");
    }

    // ---- parsing ----

    // An unknown flag to pass on as an argument (pflag's unknownFlagError)
    private sealed class UnknownFlag(string text) : Exception
    {
        public string Text { get; } = text;
    }

    private long UnknownHandling =>
        Allowlist.UnknownFlagsHandling != 0 ? Allowlist.UnknownFlagsHandling : Allowlist.UnknownFlags ? 1
        : Whitelist.UnknownFlagsHandling != 0 ? Whitelist.UnknownFlagsHandling : Whitelist.UnknownFlags ? 1 : 0;

    /// <summary>pflag's Parse. Throws <see cref="GoFlagException"/> or <see cref="GoFlagHelpException"/>.</summary>
    public void Parse(IReadOnlyList<string> arguments)
    {
        Parsed = true;
        Args = [];
        if (arguments.Count > 0) ParseArgs(arguments, (_, name, value) => SetValue(name, value));
    }

    /// <summary>pflag's ParseAll: each flag met is given to <paramref name="fn"/> instead of being set.</summary>
    public void ParseAll(IReadOnlyList<string> arguments, Action<GoFlag, string> fn)
    {
        Parsed = true;
        Args = [];
        ParseArgs(arguments, (flag, _, value) => fn(flag, value));
    }

    private void ParseArgs(IReadOnlyList<string> arguments, Action<GoFlag, string, string> set)
    {
        var args = new List<string>(arguments);
        while (args.Count > 0)
        {
            var s = args[0];
            args = args[1..];
            if (s.Length == 0 || s[0] != '-' || s.Length == 1)
            {
                Args.Add(s);
                if (_interspersed) continue;
                Args.AddRange(args);
                return;
            }
            try
            {
                if (s[1] != '-') args = ParseShortArg(s, args, set);
                else if (s.Length > 2) args = ParseLongArg(s, args, set);
                else // "--" terminates the flags
                {
                    ArgsLenAtDash = Args.Count;
                    Args.AddRange(args);
                    return;
                }
            }
            catch (UnknownFlag unknown)
            {
                Args.Add(unknown.Text);
            }
        }
    }

    private List<string> ParseLongArg(string s, List<string> args, Action<GoFlag, string, string> set)
    {
        var a = args;
        var name = s[2..];
        if (name[0] is '-' or '=') throw new GoFlagException($"bad flag syntax: {s}");
        var split = name.Split('=', 2);
        name = split[0];
        if (!_formal.TryGetValue(Normalize(name), out var flag))
        {
            if (name == "help") throw Help();
            return UnknownHandling switch
            {
                1 => split.Length >= 2 ? a : StripUnknownFlagValue(a), // "--unknown=value" keeps the next argument
                2 => throw new UnknownFlag(s),
                _ => throw new GoFlagException($"unknown flag: --{name}"),
            };
        }
        string value;
        if (split.Length == 2) value = split[1];
        else if (flag.NoOptDefVal.Length > 0) value = flag.NoOptDefVal;
        else if (a.Count > 0)
        {
            value = a[0];
            a = a[1..];
        }
        else throw new GoFlagException($"flag needs an argument: --{name}");
        set(flag, name, value);
        return a;
    }

    private List<string> ParseShortArg(string s, List<string> args, Action<GoFlag, string, string> set)
    {
        var a = args;
        var shorthands = s[1..];
        string? unknown = null;
        // pflag hands each shorthand the arguments as they were before the group, so only the last one's use counts.
        while (shorthands.Length > 0)
        {
            (shorthands, a, var passed) = ParseSingleShortArg(shorthands, args, set);
            if (passed is not null) unknown = (unknown ?? "-") + passed;
        }
        return unknown is null ? a : throw new UnknownFlag(unknown);
    }

    private (string OutShorts, List<string> OutArgs, string? Unknown) ParseSingleShortArg(string shorthands, List<string> args, Action<GoFlag, string, string> set)
    {
        var outArgs = args;
        if (shorthands.StartsWith("test.", StringComparison.Ordinal)) return ("", outArgs, null); // go test's own flags
        var outShorts = shorthands[1..];
        var c = shorthands[0];
        var withValue = shorthands.Length > 2 && shorthands[1] == '=';
        if (!_shorthands.TryGetValue(c, out var flag))
        {
            if (c == 'h') throw Help();
            return UnknownHandling switch
            {
                1 when withValue => ("", outArgs, null), // "-f=value" keeps the next argument
                1 => (outShorts, StripUnknownFlagValue(outArgs), null),
                2 when withValue => ("", outArgs, shorthands),
                2 => (outShorts, outArgs, shorthands[..1]),
                // Go reads a byte here, not a letter
                _ => throw new GoFlagException($"unknown shorthand flag: {Go.QuoteRune(c < 0x80 ? c : (char)Encoding.UTF8.GetBytes(shorthands)[0])} in -{shorthands}"),
            };
        }
        string value;
        if (withValue)
        {
            value = shorthands[2..];
            outShorts = "";
        }
        else if (flag.NoOptDefVal.Length > 0) value = flag.NoOptDefVal;
        else if (shorthands.Length > 1)
        {
            value = shorthands[1..];
            outShorts = "";
        }
        else if (args.Count > 0)
        {
            value = args[0];
            outArgs = args[1..];
        }
        else throw new GoFlagException($"flag needs an argument: {Go.QuoteRune(c)} in -{shorthands}");
        if (flag.ShorthandDeprecated.Length > 0) Output.Write($"Flag shorthand -{flag.Shorthand} has been deprecated, {flag.ShorthandDeprecated}\n");
        set(flag, flag.Name, value);
        return (outShorts, outArgs, null);
    }

    // "--unknown" (nothing follows), "--unknown --next" (kept) or "--unknown value ..." (the value is dropped).
    private static List<string> StripUnknownFlagValue(List<string> args)
    {
        if (args.Count == 0) return args;
        if (args[0].Length > 0 && args[0][0] == '-') return args;
        return args.Count > 1 ? args[1..] : [];
    }

    private GoFlagHelpException Help()
    {
        if (Usage is { } usage) usage();
        else
        {
            Output.Write($"Usage of {Name}:\n");
            PrintDefaults();
        }
        return new GoFlagHelpException();
    }

    /// <summary>
    /// pflag's readAsCSV: "" is no values, otherwise Go's encoding/csv <c>Reader.Read</c> for the first record (empty lines
    /// skipped, \r\n read as \n, "" for a quote inside a quoted field, which may span lines). Columns count bytes, as
    /// Go's do. Returns Go's error text, or null with the values added to <paramref name="fields"/>.
    /// </summary>
    internal static string? ReadCsvRecord(string value, List<string> fields) => ReadCsvRecord(value, fields, out _);

    /// <summary>As above; <paramref name="more"/> tells whether another record follows.</summary>
    internal static string? ReadCsvRecord(string value, List<string> fields, out bool more)
    {
        more = false;
        if (value.Length == 0) return null;
        var input = Encoding.UTF8.GetBytes(value);
        var offset = 0;
        var error = Record();
        more = error is null && input.AsSpan(offset).IndexOfAnyExcept((byte)'\r', (byte)'\n') >= 0;
        return error;

        string? Record()
        {
            var numLine = 0;
            // Go's readLine: the next line with its "\n" (a last line may have none), or null at the end; it counts a line
            // even then.
            byte[]? ReadLine()
            {
                numLine++;
                if (offset >= input.Length) return null;
                var end = Array.IndexOf(input, (byte)'\n', offset);
                byte[] line;
                if (end < 0)
                {
                    line = input[offset..];
                    offset = input.Length;
                    if (line[^1] == '\r') line = line[..^1]; // a trailing \r before the end is dropped
                }
                else
                {
                    line = input[offset..(end + 1)];
                    offset = end + 1;
                }
                if (line.Length >= 2 && line[^2] == '\r' && line[^1] == '\n') line = [.. line[..^2], (byte)'\n'];
                return line;
            }
            static int LengthNl(byte[] b) => b.Length > 0 && b[^1] == '\n' ? 1 : 0;

            byte[] line;
            while (true)
            {
                if (ReadLine() is not { } next) return "EOF";
                if (next.Length == LengthNl(next)) continue; // an empty line
                line = next;
                break;
            }
            var recLine = numLine;
            var posLine = numLine;
            var col = 1;
            string Error(int errLine, int column, string e) => recLine != errLine
                ? $"record on line {recLine}; parse error on line {errLine}, column {column}: {e}"
                : $"parse error on line {errLine}, column {column}: {e}";
            const string BareQuote = "bare \" in non-quoted-field", Quote = "extraneous or missing \" in quoted-field";
            var field = new List<byte>();
            while (true)
            {
                if (line.Length == 0 || line[0] != '"')
                {
                    var i = Array.IndexOf(line, (byte)',');
                    var f = i >= 0 ? line[..i] : line[..^LengthNl(line)];
                    if (Array.IndexOf(f, (byte)'"') is var j and >= 0) return Error(numLine, col + j, BareQuote);
                    fields.Add(Encoding.UTF8.GetString(f));
                    if (i < 0) return null;
                    line = line[(i + 1)..];
                    col += i + 1;
                    continue;
                }
                field.Clear();
                line = line[1..];
                col++;
                while (true)
                {
                    var i = Array.IndexOf(line, (byte)'"');
                    if (i >= 0)
                    {
                        field.AddRange(line[..i]);
                        line = line[(i + 1)..];
                        col += i + 1;
                        if (line.Length > 0 && line[0] == '"') // "" is a quote
                        {
                            field.Add((byte)'"');
                            line = line[1..];
                            col++;
                            continue;
                        }
                        if (line.Length > 0 && line[0] == ',') // the field ends; the next one follows
                        {
                            line = line[1..];
                            col++;
                            fields.Add(Encoding.UTF8.GetString([.. field]));
                            break;
                        }
                        if (LengthNl(line) == line.Length) // the record ends
                        {
                            fields.Add(Encoding.UTF8.GetString([.. field]));
                            return null;
                        }
                        return Error(numLine, col - 1, Quote);
                    }
                    if (line.Length == 0) return Error(posLine, col, Quote); // the input ends inside the quotes
                    field.AddRange(line);
                    col += line.Length;
                    line = ReadLine() ?? [];
                    if (line.Length > 0)
                    {
                        posLine++;
                        col = 1;
                    }
                }
            }
        }
    }

    // ---- help texts ----

    public void PrintDefaults() => Output.Write(FlagUsages());

    /// <summary>
    /// pflag's FlagUsagesWrapped: one line per flag that isn't hidden, the help texts aligned and wrapped at
    /// <paramref name="cols"/> columns (0: not wrapped).
    /// </summary>
    public string FlagUsages(int cols = 0)
    {
        var lines = new List<string>();
        var maxlen = 0;
        foreach (var flag in All())
        {
            if (flag.Hidden) continue;
            var line = flag.Shorthand.Length > 0 && flag.ShorthandDeprecated.Length == 0 ? $"  -{flag.Shorthand}, --{flag.Name}" : $"      --{flag.Name}";
            var (varname, usage) = UnquoteUsage(flag);
            var type = flag.Value.Type;
            if (type == "bool") line += "[=true|false]";
            else if (varname.Length > 0) line += " " + varname;
            if (flag.NoOptDefVal.Length > 0)
                line += type switch
                {
                    "string" => $"[=\"{flag.NoOptDefVal}\"]",
                    "bool" or "boolfunc" => flag.NoOptDefVal == "true" ? "" : $"[={flag.NoOptDefVal}]",
                    "count" => flag.NoOptDefVal == "+1" ? "" : $"[={flag.NoOptDefVal}]",
                    _ => $"[={flag.NoOptDefVal}]",
                };
            line += "\0";
            maxlen = Math.Max(maxlen, Encoding.UTF8.GetByteCount(line));
            line += usage;
            if (!flag.DefaultIsZero) line += type == "string" ? $" (default {Go.Quote(flag.DefValue)})" : $" (default {flag.DefValue})";
            if (flag.Deprecated.Length > 0) line += $" (DEPRECATED: {flag.Deprecated})";
            lines.Add(line);
        }
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            var sidx = line.IndexOf('\0');
            // Go's Fprintln puts a space between its three operands
            sb.Append(line, 0, sidx).Append(' ').Append(' ', maxlen - Encoding.UTF8.GetByteCount(line.AsSpan(0, sidx))).Append(' ')
                .Append(Wrap(maxlen + 2, cols, line[(sidx + 1)..])).Append('\n');
        }
        return sb.ToString();
    }

    // pflag's wrap: the text's lines indented by i, wrapped so that no line passes w columns
    private static string Wrap(int i, int w, string s)
    {
        if (w == 0) return s.Replace("\n", "\n" + new string(' ', i));
        var wrap = w - i;
        var r = "";
        if (wrap < 24)
        {
            // not enough room: the text goes on lines of its own
            i = 16;
            wrap = w - i;
            r = "\n" + new string(' ', i);
        }
        if (wrap < 24) return s.Replace("\n", r);
        const int Slop = 5; // a line may be this much longer, rather than leave a very short last one
        wrap -= Slop;
        var indent = "\n" + new string(' ', i);
        (var l, s) = WrapN(wrap, Slop, s);
        r += l.Replace("\n", indent);
        while (s.Length > 0)
        {
            (l, s) = WrapN(wrap, Slop, s);
            r += indent + l.Replace("\n", indent);
        }
        return r;
    }

    // pflag's wrapN: the start of s, up to i characters (or slop more), and the rest
    private static (string Line, string Left) WrapN(int i, int slop, string s)
    {
        if (i + slop > s.Length) return (s, "");
        ReadOnlySpan<char> blank = [' ', '\t', '\n'];
        var w = s.AsSpan(0, i).LastIndexOfAny(blank);
        if (w <= 0)
        {
            // no blank before column i: the first one after it ends the line
            var next = s.AsSpan().IndexOfAny(blank);
            return next <= 0 ? (s, "") : (s[..next], s[(next + 1)..]);
        }
        var newLine = s.LastIndexOf('\n', i - 1);
        return newLine > 0 && newLine < w ? (s[..newLine], s[(newLine + 1)..]) : (s[..w], s[(w + 1)..]);
    }

    // pflag's UnquoteUsage: a `name` in the help text names the value; otherwise the type does.
    private static (string Name, string Usage) UnquoteUsage(GoFlag flag)
    {
        var usage = flag.Usage;
        var i = usage.IndexOf('`');
        if (i >= 0 && usage.IndexOf('`', i + 1) is var j and >= 0)
        {
            var name = usage[(i + 1)..j];
            return (name, usage[..i] + name + usage[(j + 1)..]);
        }
        return (flag.Value.Type switch
        {
            "bool" or "boolfunc" => "",
            "func" => "value",
            "float64" => "float",
            "int64" => "int",
            "uint64" => "uint",
            "stringSlice" => "strings",
            "intSlice" => "ints",
            "uintSlice" => "uints",
            "boolSlice" => "bools",
            var type => type,
        }, usage);
    }
}
