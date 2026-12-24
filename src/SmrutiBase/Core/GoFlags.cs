using System.Globalization;
using System.Text;

namespace SmrutiBase;

/// <summary>A command-line flag error, with pflag's text ("unknown flag: --nope").</summary>
internal sealed class GoFlagException(string message) : Exception(message);

/// <summary>pflag's ErrHelp: "-h" or "--help" where no help flag is defined, which stops the parse.</summary>
internal sealed class GoFlagHelpException() : Exception("pflag: help requested");

/// <summary>
/// A port of spf13/pflag v1.1.0's <c>FlagSet</c>, the version PocketBase 0.43 is built with: <c>Parse</c> ("--name=value",
/// "--name value" (a bool flag takes no value unless written with "="), shorthand groups ("-hv"), "--" ending the
/// flags, "-" as an argument, flags anywhere among the arguments) and <c>FlagUsages</c> (the flag lines of a help text).
/// With <see cref="IgnoreUnknown"/> (cobra's FParseErrWhitelist) an unknown flag is skipped together with a following
/// argument that doesn't start with "-". Errors stop the parse; values set before them are kept.
/// </summary>
internal sealed class GoFlagSet
{
    internal enum Kind { Bool, String, Int, StringSlice }

    /// <summary>A flag: its name, type, help text, default as the help text shows it, and shorthand ('\0' for none).</summary>
    internal sealed record Flag(string Name, Kind Type, string Usage, string DefValue = "", char Shorthand = '\0')
    {
        /// <summary>The command fails when the flag isn't given (cobra's MarkFlagRequired).</summary>
        public bool Required { get; init; }

        /// <summary>pflag's defaultIsZeroValue: the help text shows no "(default ...)".</summary>
        public bool DefaultIsZero => Type switch
        {
            Kind.Bool => DefValue is "false" or "",
            Kind.Int => DefValue == "0",
            Kind.StringSlice => DefValue == "[]",
            _ => DefValue == "",
        };
    }

    private readonly Dictionary<string, Flag> _formal = new(StringComparer.Ordinal);
    private readonly Dictionary<char, Flag> _shorthands = [];
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _slices = new(StringComparer.Ordinal);

    /// <summary>Skip unknown flags instead of failing (cobra's FParseErrWhitelist.UnknownFlags).</summary>
    public bool IgnoreUnknown { get; init; }

    /// <summary>The arguments that aren't flags (pflag's Args()).</summary>
    public List<string> Args { get; } = [];

    /// <summary>Adds a flag unless one with its name exists (pflag's AddFlagSet).</summary>
    public GoFlagSet Add(Flag flag)
    {
        if (!_formal.TryAdd(flag.Name, flag)) return this;
        if (flag.Shorthand != '\0') _shorthands[flag.Shorthand] = flag;
        return this;
    }

    public bool Knows(string name) => _formal.ContainsKey(name);

    public bool KnowsShorthand(char c) => _shorthands.ContainsKey(c);

    /// <summary>cobra's hasNoOptDefVal: a known flag that needs no value (a bool).</summary>
    public bool HasNoOptDefVal(string name) => _formal.TryGetValue(name, out var f) && f.Type == Kind.Bool;

    /// <summary>cobra's shortHasNoOptDefVal: the first character is a known bool shorthand.</summary>
    public bool ShortHasNoOptDefVal(string name) => name.Length > 0 && _shorthands.TryGetValue(name[0], out var f) && f.Type == Kind.Bool;

    /// <summary>Whether the flag was given (pflag's Changed).</summary>
    public bool Changed(string name) => _values.ContainsKey(name) || _slices.ContainsKey(name);

    /// <summary>The flag of that name, or null.</summary>
    public Flag? Lookup(string name) => _formal.GetValueOrDefault(name);

    /// <summary>The number of flags given (pflag's NFlag).</summary>
    public int Given => _values.Count + _slices.Count;

    /// <summary>The required flags that weren't given, by name (cobra's ValidateRequiredFlags).</summary>
    public List<string> Missing() =>
        [.. _formal.Values.Where(f => f.Required && !Changed(f.Name)).Select(f => f.Name).Order(StringComparer.Ordinal)];

    /// <summary>Sets a flag as an argument does (pflag's Set).</summary>
    public void SetValue(string name, string value) => Set(Lookup(name) ?? throw new GoFlagException($"no such flag -{name}"), value);

    /// <summary>The flag's value: the one given, else its default.</summary>
    public string Get(string name) => _values.TryGetValue(name, out var v) ? v : _formal.TryGetValue(name, out var f) ? f.DefValue : "";

    public bool GetBool(string name) => Get(name) == "true";

    public long GetInt(string name) => long.TryParse(Get(name), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : 0;

    /// <summary>A string slice flag's values: the ones given, else the default (written as "[a,b]").</summary>
    public IReadOnlyList<string> GetStrings(string name)
    {
        if (_slices.TryGetValue(name, out var v)) return v;
        var def = _formal.TryGetValue(name, out var f) ? f.DefValue : "[]";
        return def is "[]" or "" ? [] : def[1..^1].Split(',');
    }

    /// <summary>pflag's parseArgs. Throws <see cref="GoFlagException"/> or <see cref="GoFlagHelpException"/>.</summary>
    public void Parse(IReadOnlyList<string> arguments)
    {
        var args = new List<string>(arguments);
        while (args.Count > 0)
        {
            var s = args[0];
            args = args[1..];
            if (s.Length == 0 || s[0] != '-' || s.Length == 1)
            {
                Args.Add(s); // cobra keeps flags interspersed with arguments
                continue;
            }
            if (s[1] == '-')
            {
                if (s.Length == 2) // "--" terminates the flags
                {
                    Args.AddRange(args);
                    break;
                }
                args = ParseLongArg(s, args);
            }
            else args = ParseShortArg(s, args);
        }
    }

    private List<string> ParseLongArg(string s, List<string> args)
    {
        var a = args;
        var name = s[2..];
        if (name.Length == 0 || name[0] is '-' or '=') throw new GoFlagException($"bad flag syntax: {s}");
        var split = name.Split('=', 2);
        name = split[0];
        if (!_formal.TryGetValue(name, out var flag))
        {
            if (name == "help") throw new GoFlagHelpException();
            if (IgnoreUnknown) return split.Length >= 2 ? a : StripUnknownFlagValue(a); // "--unknown=value" keeps the next argument
            throw new GoFlagException($"unknown flag: --{name}");
        }
        string value;
        if (split.Length == 2) value = split[1];
        else if (flag.Type == Kind.Bool) value = "true";
        else if (a.Count > 0)
        {
            value = a[0];
            a = a[1..];
        }
        else throw new GoFlagException($"flag needs an argument: --{name}");
        Set(flag, value);
        return a;
    }

    private List<string> ParseShortArg(string s, List<string> args)
    {
        var a = args;
        var shorthands = s[1..];
        // pflag hands each shorthand the arguments as they were before the group, so only the last one's use counts.
        while (shorthands.Length > 0) (shorthands, a) = ParseSingleShortArg(shorthands, args);
        return a;
    }

    private (string OutShorts, List<string> OutArgs) ParseSingleShortArg(string shorthands, List<string> args)
    {
        var outArgs = args;
        if (shorthands.StartsWith("test.", StringComparison.Ordinal)) return ("", outArgs); // go test's own flags
        var outShorts = shorthands[1..];
        var c = shorthands[0];
        if (!_shorthands.TryGetValue(c, out var flag))
        {
            if (c == 'h') throw new GoFlagHelpException();
            if (IgnoreUnknown)
            {
                if (shorthands.Length > 2 && shorthands[1] == '=') return ("", outArgs); // "-f=value" keeps the next argument
                return (outShorts, StripUnknownFlagValue(outArgs));
            }
            throw new GoFlagException($"unknown shorthand flag: {Go.QuoteRune(c)} in -{shorthands}");
        }
        string value;
        if (shorthands.Length > 2 && shorthands[1] == '=')
        {
            value = shorthands[2..];
            outShorts = "";
        }
        else if (flag.Type == Kind.Bool) value = "true";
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
        Set(flag, value);
        return (outShorts, outArgs);
    }

    // "--unknown" (nothing follows), "--unknown --next" (kept) or "--unknown value ..." (the value is dropped).
    private static List<string> StripUnknownFlagValue(List<string> args)
    {
        if (args.Count == 0) return args;
        if (args[0].Length > 0 && args[0][0] == '-') return args;
        return args.Count > 1 ? args[1..] : [];
    }

    private void Set(Flag flag, string value)
    {
        switch (flag.Type)
        {
            case Kind.Bool:
                _values[flag.Name] = ParseBool(value) ?? throw Invalid(flag, value, "must be true or false") ? "true" : "false";
                break;
            case Kind.Int:
                // strconv.ParseInt(s, 0, 0): "" is an error here (a form value reads it as 0)
                if (value.Length == 0 || GoShape.ParseFormInt(value, out var n) is not null) throw Invalid(flag, value, "must be an integer");
                _values[flag.Name] = n.ToString(CultureInfo.InvariantCulture);
                break;
            case Kind.StringSlice:
                // Each value is one CSV line; the first use replaces the default, later ones add to it.
                var items = new List<string>();
                if (ReadCsvRecord(value, items) is { } error) throw Invalid(flag, value, error);
                if (_slices.TryGetValue(flag.Name, out var before)) before.AddRange(items);
                else _slices[flag.Name] = items;
                break;
            default:
                _values[flag.Name] = value;
                break;
        }
    }

    // Go's strconv.ParseBool.
    private static bool? ParseBool(string s) => s switch
    {
        "1" or "t" or "T" or "TRUE" or "true" or "True" => true,
        "0" or "f" or "F" or "FALSE" or "false" or "False" => false,
        _ => null,
    };

    private static GoFlagException Invalid(Flag flag, string value, string cause)
    {
        var name = flag.Shorthand != '\0' ? $"-{flag.Shorthand}, --{flag.Name}" : $"--{flag.Name}";
        return new GoFlagException($"invalid argument {Go.Quote(value)} for {Go.Quote(name)} flag: {cause}");
    }

    /// <summary>
    /// pflag's readAsCSV: "" is no values, otherwise Go's encoding/csv <c>Reader.Read</c> for the first record (empty lines
    /// skipped, \r\n read as \n, "" for a quote inside a quoted field, which may span lines). Columns count bytes, as
    /// Go's do. Returns Go's error text, or null with the values added to <paramref name="fields"/>.
    /// </summary>
    internal static string? ReadCsvRecord(string value, List<string> fields)
    {
        if (value.Length == 0) return null;
        var input = Encoding.UTF8.GetBytes(value);
        var offset = 0;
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

    /// <summary>pflag's FlagUsages: one line per flag, sorted by name, the help texts aligned.</summary>
    public static string FlagUsages(IEnumerable<Flag> flags)
    {
        var lines = new List<string>();
        var maxlen = 0;
        foreach (var flag in flags.OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            var line = flag.Shorthand != '\0' ? $"  -{flag.Shorthand}, --{flag.Name}" : $"      --{flag.Name}";
            var (varname, usage) = UnquoteUsage(flag);
            if (flag.Type == Kind.Bool) line += "[=true|false]";
            else if (varname.Length > 0) line += " " + varname;
            line += "\0";
            maxlen = Math.Max(maxlen, line.Length);
            line += usage;
            if (!flag.DefaultIsZero) line += flag.Type == Kind.String ? $" (default {Go.Quote(flag.DefValue)})" : $" (default {flag.DefValue})";
            lines.Add(line);
        }
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            var sidx = line.IndexOf('\0');
            // Go's Fprintln puts a space between its three operands; a help text's own new lines are indented to the column.
            sb.Append(line[..sidx]).Append(' ').Append(' ', maxlen - sidx).Append(' ')
                .Append(line[(sidx + 1)..].Replace("\n", "\n" + new string(' ', maxlen + 2))).Append('\n');
        }
        return sb.ToString();
    }

    // pflag's UnquoteUsage: a `name` in the help text names the value; otherwise the type does.
    private static (string Name, string Usage) UnquoteUsage(Flag flag)
    {
        var usage = flag.Usage;
        var i = usage.IndexOf('`');
        if (i >= 0 && usage.IndexOf('`', i + 1) is var j and >= 0)
        {
            var name = usage[(i + 1)..j];
            return (name, usage[..i] + name + usage[(j + 1)..]);
        }
        return (flag.Type switch { Kind.String => "string", Kind.Int => "int", Kind.StringSlice => "strings", _ => "" }, usage);
    }
}
