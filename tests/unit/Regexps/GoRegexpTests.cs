using System.Globalization;
using System.Text;
using System.Text.Json;
using SmrutiBase.GoRegexp;

namespace SmrutiBase.Tests.Regexps;

/// <summary>
/// The tests of Go's regexp and regexp/syntax (src/regexp, BSD License, Copyright (c) 2009 The Go Authors) in
/// vectors/regexp.json: what a pattern is read as, what Go refuses and with which words, and what matches.
/// </summary>
public class GoRegexpTests
{
    private const ParseFlags MatchNL = ParseFlags.ClassNL | ParseFlags.DotNL;

    private static List<JsonElement> Rows(JsonDocument doc, string name) => [.. doc.RootElement.GetProperty(name).EnumerateArray()];

    // null for a text that isn't UTF-8, which a .NET string can't hold
    private static string? Text(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    private static string Repeat(string s, int n) => new StringBuilder(s.Length * n).Insert(0, s, n).ToString();

    [Theory]
    [InlineData("trees", MatchNL | ParseFlags.PerlX | ParseFlags.UnicodeGroups, 160)]
    [InlineData("foldTrees", ParseFlags.FoldCase, 6)]
    [InlineData("literalTrees", ParseFlags.Literal, 1)]
    [InlineData("newlineTrees", MatchNL, 4)]
    [InlineData("noNewlineTrees", ParseFlags.None, 4)]
    internal void Reads_a_pattern_as_Go_does(string table, ParseFlags flags, int count)
    {
        using var doc = Vectors.Read("regexp.json");
        var rows = Rows(doc, table);
        Assert.Equal(count, rows.Count);
        Assert.All(rows, row =>
        {
            var pattern = row[0].GetString()!;
            var tree = Dump(GoRegexpParser.Parse(pattern, flags));
            var want = row[1].GetString() ?? Class(row[2].GetString()!);
            if (want.Length > 0) Assert.Equal(pattern + " " + want, pattern + " " + tree); // no tree: that it can be read is the test
        });
    }

    [Fact]
    public void Refuses_what_Go_refuses()
    {
        using var doc = Vectors.Read("regexp.json");
        var invalid = Rows(doc, "invalid").Select(Text).OfType<string>().ToList();
        Assert.Equal(35, invalid.Count);
        // too deep, too long, too many letters: Go's table makes them with strings.Repeat
        invalid.AddRange([
            Repeat("(", 1000) + Repeat(")", 1000), Repeat("(?:", 1000) + Repeat(")*", 1000),
            "(" + Repeat("(xx?)", 1000) + "){1000}", Repeat("(xx?){1000}", 1000), Repeat(@"\pL", 27000),
        ]);
        Assert.All(invalid, pattern =>
        {
            Assert.Throws<GoRegexpException>(() => GoRegexpParser.Parse(pattern, ParseFlags.Perl));
            Assert.Throws<GoRegexpException>(() => GoRegexpParser.Parse(pattern, ParseFlags.None));
        });
        Assert.All(Rows(doc, "onlyPerl"), row =>
        {
            GoRegexpParser.Parse(row.GetString()!, ParseFlags.Perl);
            Assert.Throws<GoRegexpException>(() => GoRegexpParser.Parse(row.GetString()!, ParseFlags.None));
        });
        Assert.All(Rows(doc, "onlyPosix"), row =>
        {
            GoRegexpParser.Parse(row.GetString()!, ParseFlags.None);
            Assert.Throws<GoRegexpException>(() => GoRegexpParser.Parse(row.GetString()!, ParseFlags.Perl));
        });
    }

    [Fact]
    public void Reads_what_may_be_as_deep_or_as_long()
    {
        GoRegexpParser.Parse(Repeat("(", 999) + Repeat(")", 999), ParseFlags.Perl);
        GoRegexpParser.Parse(Repeat("(?:", 999) + Repeat(")*", 999), ParseFlags.Perl);
        GoRegexpParser.Parse("(" + Repeat("|", 12345) + ")", ParseFlags.Perl);
    }

    [Fact]
    public void Says_what_is_wrong_in_Go_s_words()
    {
        using var doc = Vectors.Read("regexp.json");
        Assert.All(Rows(doc, "good"), row => Assert.Null(GoRegex.CompileError(row.GetString()!)));
        var errors = Rows(doc, "errors");
        Assert.Equal(11, errors.Count);
        Assert.All(errors, row => Assert.Contains(row[1].GetString()!, GoRegex.CompileError(row[0].GetString()!)));
        Assert.Contains("expression too large", GoRegex.CompileError(Repeat(@"\pL", 27000)));
    }

    [Fact]
    public void Finds_what_Go_finds()
    {
        using var doc = Vectors.Read("regexp.json");
        var cases = Rows(doc, "find").Where(c => Text(c[0]) is not null && Text(c[1]) is not null).ToList();
        Assert.Equal(87, cases.Count);
        Assert.Contains(cases, c => !c[2].GetBoolean());
        Assert.All(cases, c => Assert.Equal(c[2].GetBoolean(), GoRegex.Compile(c[0].GetString()!).IsMatch(c[1].GetString()!)));
        Assert.All(cases, c => Assert.Equal(c[2].GetBoolean(), Exact(c[0].GetString()!).IsMatch(c[1].GetString()!)));
    }

    // The matcher that only some patterns need, for any pattern.
    private static GoRegexNfa Exact(string pattern) => new(GoRegexpParser.Parse(pattern, ParseFlags.Perl));

    /// <summary>What .NET's own Regex gets wrong (its (?:b+|){2} doesn't match an empty text), or never ends on.</summary>
    [Theory]
    [InlineData("^(b+|)+$", "", true)]
    [InlineData("^(b+|)+$", "bb", true)]
    [InlineData("^(b+|)+$", "a", false)]
    [InlineData("^(b+|){2}$", "", true)]
    [InlineData("^(aa|a|(x)?){2}b$", "b", true)]
    [InlineData(@"(?s)\b*\n?\b+$", "Éb_ ", false)]
    [InlineData(@"(?s)\b*\n?\b+$", "Éb_", true)]
    [InlineData("^(a*)*$", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaab", false)]
    [InlineData(@"^(\b\w+\b ?)*$", "one two three four five six seven eight nine ten!", false)]
    [InlineData("^(|a){1000}$", "a", true)]
    [InlineData(@"\B", "😀", true)]
    [InlineData(@"^\B.\B$", "😀", true)]
    [InlineData("(?m)^(|x)+$", "a\n\nb", true)]
    [InlineData("(?i)^(k|)+$", "K\u212Ak", true)]
    public void Matches_what_dotNET_gets_wrong(string pattern, string text, bool matches)
    {
        Assert.Equal(matches, GoRegex.Compile(pattern).IsMatch(text));
        Assert.Equal(matches, Exact(pattern).IsMatch(text));
    }

    /// <summary>RE2's search tests: each pattern on each text of its block, for a part of the text and for all of it.</summary>
    [Fact]
    public void Searches_as_RE2_does()
    {
        using var doc = Vectors.Read("regexp.json");
        var wrong = new List<string>();
        var searches = 0;
        foreach (var block in Rows(doc, "search"))
        {
            var texts = block.GetProperty("texts").EnumerateArray().Select(Text).ToList();
            foreach (var row in block.GetProperty("patterns").EnumerateArray())
            {
                var (pattern, results) = (Text(row[0]), row[1].GetString()!);
                if (pattern is null) continue;
                if (GoRegex.CompileError(pattern) is { } error)
                {
                    if (error != @"error parsing regexp: invalid escape sequence: `\C`") wrong.Add(pattern + ": " + error);
                    continue;
                }
                var (part, whole) = (GoRegex.Compile(pattern), GoRegex.Compile(@"\A(?:" + pattern + @")\z"));
                var (exactPart, exactWhole) = (Exact(pattern), Exact(@"\A(?:" + pattern + @")\z"));
                for (var i = 0; i < texts.Count; i++)
                {
                    if (texts[i] is not { } text || results[i] == '-') continue;
                    searches += 2;
                    var got = (whole.IsMatch(text) ? 1 : 0) + (part.IsMatch(text) ? 2 : 0);
                    var exact = (exactWhole.IsMatch(text) ? 1 : 0) + (exactPart.IsMatch(text) ? 2 : 0);
                    if (exact != results[i] - '0') wrong.Add($"exactly: {pattern} on {JsonSerializer.Serialize(text)}: {exact}, not {results[i]}");
                    if (got != results[i] - '0') wrong.Add($"{pattern} on {JsonSerializer.Serialize(text)}: {got}, not {results[i]}");
                }
            }
        }
        Assert.Equal([], wrong);
        Assert.True(searches > 3000, searches + " searches");
    }

    /// <summary>A letter of two UTF-16 units is one character: no pattern may look between its halves (B63).</summary>
    [Theory]
    [InlineData(@"\B", "a😀b", false)]
    [InlineData(@"\B", "😀", true)]
    [InlineData(@"\B", "😀😀", true)]
    [InlineData(@"\B", "a😀b😀c", false)]
    [InlineData(@"\b", "a😀b", true)]
    [InlineData(@"^.\B.$", "😀😀", true)]
    [InlineData(@"^.\B$", "😀", true)]
    public void Never_looks_inside_a_character(string pattern, string text, bool matches) => Assert.Equal(matches, GoRegex.MatchString(pattern, text));

    // ---- the tree as Go's parse_test.go writes it

    private static string Class(string function)
    {
        var (upper, unassigned, aboriginal) = (GoUnicode.Category("Lu")!, GoUnicode.Category("Cn")!, GoUnicode.Script("Canadian_Aboriginal")!);
        Func<int, bool> holds = function switch
        {
            "mkCharClass(unicode.IsUpper)" => r => GoUnicode.In(upper, r),
            "mkCharClass(isUpperFold)" => r => Orbit(r).Any(x => GoUnicode.In(upper, x)),
            _ when function.Contains("Canadian_Aboriginal") => r => GoUnicode.In(aboriginal, r),
            _ when function.Contains("!unicode.In") && function.Contains("Cn") => r => !GoUnicode.In(unassigned, r),
            _ when function.Contains("Cn") => r => GoUnicode.In(unassigned, r),
            _ => throw new InvalidOperationException(function),
        };
        var re = new Regexp { Op = Op.CharClass };
        var lo = -1;
        for (var r = 0; r <= GoUnicode.MaxRune + 1; r++)
        {
            if (r <= GoUnicode.MaxRune && holds(r))
            {
                if (lo < 0) lo = r;
            }
            else if (lo >= 0)
            {
                re.Rune.AddRange([lo, r - 1]);
                lo = -1;
            }
        }
        return Dump(re);
    }

    private static IEnumerable<int> Orbit(int r)
    {
        yield return r;
        for (var x = GoUnicode.SimpleFold(r); x != r; x = GoUnicode.SimpleFold(x)) yield return x;
    }

    private static string Dump(Regexp re)
    {
        var b = new StringBuilder();
        Write(b, re);
        return b.ToString();
    }

    private static void Write(StringBuilder b, Regexp re)
    {
        var name = re.Op switch
        {
            Op.NoMatch => "no", Op.EmptyMatch => "emp", Op.CharClass => "cc", Op.AnyCharNotNL => "dnl", Op.AnyChar => "dot",
            Op.BeginLine => "bol", Op.EndLine => "eol", Op.BeginText => "bot", Op.EndText => "eot", Op.WordBoundary => "wb",
            Op.NoWordBoundary => "nwb", Op.Capture => "cap", Op.Star => "star", Op.Plus => "plus", Op.Quest => "que",
            Op.Repeat => "rep", Op.Concat => "cat", Op.Alternate => "alt", Op.Literal => re.Rune.Count > 1 ? "str" : "lit",
            _ => "op" + (int)re.Op,
        };
        if (re.Op is Op.Star or Op.Plus or Op.Quest or Op.Repeat && (re.Flags & ParseFlags.NonGreedy) != 0) b.Append('n');
        b.Append(name);
        if (re.Op == Op.Literal && (re.Flags & ParseFlags.FoldCase) != 0 && re.Rune.Any(r => GoUnicode.SimpleFold(r) != r)) b.Append("fold");
        b.Append('{');
        switch (re.Op)
        {
            case Op.EndText when (re.Flags & ParseFlags.WasDollar) == 0:
                b.Append(@"\z");
                break;
            case Op.Literal:
                foreach (var r in re.Rune) b.Append(new Rune(r).ToString());
                break;
            case Op.Concat or Op.Alternate:
                foreach (var sub in re.Sub) Write(b, sub);
                break;
            case Op.Star or Op.Plus or Op.Quest:
                Write(b, re.Sub[0]);
                break;
            case Op.Repeat:
                b.Append(CultureInfo.InvariantCulture, $"{re.Min},{re.Max} ");
                Write(b, re.Sub[0]);
                break;
            case Op.Capture:
                if (re.Name.Length > 0) b.Append(re.Name).Append(':');
                Write(b, re.Sub[0]);
                break;
            case Op.CharClass:
                b.AppendJoin(' ', re.Rune.Chunk(2).Select(x => x[0] == x[1] ? $"0x{x[0]:x}" : $"0x{x[0]:x}-0x{x[1]:x}"));
                break;
        }
        b.Append('}');
    }
}
