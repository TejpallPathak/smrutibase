using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SmrutiBase.GoRegexp;

/// <summary>
/// A pattern read as Go's regexp.Compile reads it (the syntax and errors of RE2, through the ported parser), matched
/// with Go's meaning by a .NET Regex built from its parse tree: characters are Unicode code points (a surrogate pair
/// is one), \d \w \s and \b are ASCII, $ without (?m) is only the end of the text, (?i) folds case as Go's
/// unicode.SimpleFold does, and \p{...} uses Go's Unicode tables. Patterns without \b or \B run on .NET's
/// NonBacktracking engine, in linear time as Go's; the look-arounds that make up Go's ASCII \b need the backtracking
/// engine, which gets a time limit.
/// </summary>
internal sealed class GoRegex
{
    private static readonly ConcurrentDictionary<string, GoRegex> Cache = new(StringComparer.Ordinal);
    private static readonly TimeSpan BacktrackingLimit = TimeSpan.FromSeconds(1);

    public string Pattern { get; }

    /// <summary>The .NET pattern this one was turned into.</summary>
    public string NetPattern { get; }

    private readonly Regex _regex;

    private GoRegex(string pattern, string netPattern, Regex regex)
    {
        Pattern = pattern;
        NetPattern = netPattern;
        _regex = regex;
    }

    /// <summary>regexp.Compile; throws GoRegexpException with Go's error text.</summary>
    public static GoRegex Compile(string pattern)
    {
        if (Cache.TryGetValue(pattern, out var cached)) return cached;
        var tree = GoRegexpParser.Parse(pattern, ParseFlags.Perl);
        var emitter = new Emitter();
        emitter.Emit(tree);
        var net = emitter.ToString();
        Regex regex;
        if (!emitter.NeedsLookaround)
        {
            try
            {
                regex = new Regex(net, RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
            }
            catch (NotSupportedException)
            {
                regex = new Regex(net, RegexOptions.Multiline | RegexOptions.CultureInvariant, BacktrackingLimit);
            }
        }
        else regex = new Regex(net, RegexOptions.Multiline | RegexOptions.CultureInvariant, BacktrackingLimit);
        var compiled = new GoRegex(pattern, net, regex);
        if (Cache.Count > 1000) Cache.Clear();
        Cache[pattern] = compiled;
        return compiled;
    }

    /// <summary>regexp.Compile's error text, or null when the pattern compiles.</summary>
    public static string? CompileError(string pattern)
    {
        try
        {
            Compile(pattern);
            return null;
        }
        catch (GoRegexpException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>regexp.MatchString: false for a pattern that doesn't compile (as PocketBase ignores that error).</summary>
    public static bool MatchString(string pattern, string s)
    {
        try
        {
            return Compile(pattern).IsMatch(s);
        }
        catch (GoRegexpException)
        {
            return false;
        }
    }

    /// <summary>Regexp.MatchString. A backtracking match that runs out of time counts as no match.</summary>
    public bool IsMatch(string s)
    {
        try
        {
            return _regex.IsMatch(s);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    // ---- the .NET pattern ----

    private sealed class Emitter
    {
        private readonly StringBuilder _b = new();
        public bool NeedsLookaround;

        private const string Word = "[0-9A-Za-z_]";

        public override string ToString() => _b.ToString();

        public void Emit(Regexp re)
        {
            switch (re.Op)
            {
                case Op.NoMatch:
                    _b.Append(NoMatch);
                    break;
                case Op.EmptyMatch:
                    _b.Append("(?:)");
                    break;
                case Op.Literal:
                    foreach (var r in re.Rune)
                    {
                        if ((re.Flags & ParseFlags.FoldCase) != 0)
                        {
                            var orbit = new List<int> { r, r };
                            for (var f = GoUnicode.SimpleFold(r); f != r; f = GoUnicode.SimpleFold(f)) orbit.AddRange([f, f]);
                            EmitClass(orbit);
                        }
                        else EmitRune(r);
                    }
                    break;
                case Op.CharClass:
                    EmitClass(re.Rune);
                    break;
                case Op.AnyCharNotNL:
                    EmitClass([0, '\n' - 1, '\n' + 1, GoUnicode.MaxRune]);
                    break;
                case Op.AnyChar:
                    EmitClass([0, GoUnicode.MaxRune]);
                    break;
                case Op.BeginLine:
                    _b.Append('^'); // Multiline: the start, or after \n
                    break;
                case Op.EndLine:
                    _b.Append('$'); // Multiline: the end, or before \n
                    break;
                case Op.BeginText:
                    _b.Append(@"\A");
                    break;
                case Op.EndText:
                    _b.Append(@"\z");
                    break;
                case Op.WordBoundary:
                    NeedsLookaround = true;
                    _b.Append($"(?:(?<={Word})(?!{Word})|(?<!{Word})(?={Word}))");
                    break;
                case Op.NoWordBoundary:
                    NeedsLookaround = true;
                    // never between the two UTF-16 units of one character, where Go has no place to look at
                    _b.Append($@"(?:(?<={Word})(?={Word})|(?<!{Word})(?!{Word})(?!(?<=[\uD800-\uDBFF])[\uDC00-\uDFFF]))");
                    break;
                case Op.Capture:
                    _b.Append("(?:");
                    Emit(re.Sub[0]);
                    _b.Append(')');
                    break;
                case Op.Star or Op.Plus or Op.Quest:
                    _b.Append("(?:");
                    Emit(re.Sub[0]);
                    _b.Append(')').Append(re.Op switch { Op.Star => '*', Op.Plus => '+', _ => '?' });
                    if ((re.Flags & ParseFlags.NonGreedy) != 0) _b.Append('?');
                    break;
                case Op.Repeat:
                    _b.Append("(?:");
                    Emit(re.Sub[0]);
                    _b.Append("){").Append(re.Min.ToString(CultureInfo.InvariantCulture));
                    if (re.Max == -1) _b.Append(',');
                    else if (re.Max != re.Min) _b.Append(',').Append(re.Max.ToString(CultureInfo.InvariantCulture));
                    _b.Append('}');
                    if ((re.Flags & ParseFlags.NonGreedy) != 0) _b.Append('?');
                    break;
                case Op.Concat:
                    foreach (var sub in re.Sub) Emit(sub);
                    break;
                case Op.Alternate:
                    _b.Append("(?:");
                    for (var i = 0; i < re.Sub.Count; i++)
                    {
                        if (i > 0) _b.Append('|');
                        Emit(re.Sub[i]);
                    }
                    _b.Append(')');
                    break;
                default:
                    throw new InvalidOperationException("unexpected regexp op " + re.Op);
            }
        }

        // nothing matches it (a class of no UTF-16 unit)
        private const string NoMatch = @"[^\u0000-￿]";

        private void EmitRune(int r)
        {
            if (r is >= 0xD800 and <= 0xDFFF)
            {
                // a surrogate code point: never in valid text
                _b.Append(NoMatch);
                return;
            }
            if (r < 0x10000)
            {
                Unit(r);
                return;
            }
            var s = char.ConvertFromUtf32(r);
            Unit(s[0]);
            Unit(s[1]);
        }

        private void Unit(int u)
        {
            if (u < 0x80 && (char.IsAsciiLetterOrDigit((char)u) || u == '_')) _b.Append((char)u);
            else _b.Append("\\u").Append(u.ToString("X4", CultureInfo.InvariantCulture));
        }

        // a class of code point ranges: the BMP part as one .NET class, each supplementary range as surrogate pairs
        private void EmitClass(List<int> ranges)
        {
            var clean = new List<int>(ranges);
            GoRegexpParser.CleanClass(clean);
            var bmp = new StringBuilder();
            var astral = new List<string>();
            for (var i = 0; i < clean.Count; i += 2)
            {
                int lo = clean[i], hi = clean[i + 1];
                // the BMP below the surrogates, then above them
                AddBmp(bmp, lo, Math.Min(hi, 0xD7FF));
                AddBmp(bmp, Math.Max(lo, 0xE000), Math.Min(hi, 0xFFFF));
                if (hi >= 0x10000) AddAstral(astral, Math.Max(lo, 0x10000), hi);
            }
            if (bmp.Length == 0 && astral.Count == 0)
            {
                _b.Append(NoMatch);
                return;
            }
            if (astral.Count == 0)
            {
                _b.Append('[').Append(bmp).Append(']');
                return;
            }
            _b.Append("(?:");
            var first = true;
            if (bmp.Length > 0)
            {
                _b.Append('[').Append(bmp).Append(']');
                first = false;
            }
            foreach (var alt in astral)
            {
                if (!first) _b.Append('|');
                _b.Append(alt);
                first = false;
            }
            _b.Append(')');
        }

        private static void AddBmp(StringBuilder b, int lo, int hi)
        {
            if (lo > hi) return;
            b.Append("\\u").Append(lo.ToString("X4", CultureInfo.InvariantCulture));
            if (hi != lo) b.Append("-\\u").Append(hi.ToString("X4", CultureInfo.InvariantCulture));
        }

        private static void AddAstral(List<string> alts, int lo, int hi)
        {
            int hl = High(lo), ll = Low(lo), hh = High(hi), lh = Low(hi);
            if (hl == hh)
            {
                alts.Add(Pair(hl, hl, ll, lh));
                return;
            }
            alts.Add(Pair(hl, hl, ll, 0xDFFF));
            if (hl + 1 <= hh - 1) alts.Add(Pair(hl + 1, hh - 1, 0xDC00, 0xDFFF));
            alts.Add(Pair(hh, hh, 0xDC00, lh));
        }

        private static int High(int r) => 0xD800 + ((r - 0x10000) >> 10);

        private static int Low(int r) => 0xDC00 + ((r - 0x10000) & 0x3FF);

        private static string Pair(int hlo, int hhi, int llo, int lhi) => Range(hlo, hhi) + Range(llo, lhi);

        private static string Range(int lo, int hi) => lo == hi
            ? "\\u" + lo.ToString("X4", CultureInfo.InvariantCulture)
            : "[\\u" + lo.ToString("X4", CultureInfo.InvariantCulture) + "-\\u" + hi.ToString("X4", CultureInfo.InvariantCulture) + "]";
    }
}
