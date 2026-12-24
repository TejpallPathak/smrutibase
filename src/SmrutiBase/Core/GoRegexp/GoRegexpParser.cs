using System.Text;

namespace SmrutiBase.GoRegexp;

// A port of Go's regexp/syntax parser (src/regexp/syntax/parse.go, perl_groups.go and Regexp.Equal from regexp.go;
// BSD-3-Clause, Copyright 2011 The Go Authors), at the Go release that built the pinned PocketBase. It reads a
// pattern as PocketBase's regexp.Compile does: the same syntax (RE2: no back-references or look-arounds), the same
// errors with the same excerpts, and the same parse tree, which GoRegex turns into a .NET pattern with Go's meaning.
// The pattern is read as UTF-8 bytes, as Go reads a string, so positions and excerpts are Go's.

internal enum Op : byte
{
    NoMatch = 1, EmptyMatch, Literal, CharClass, AnyCharNotNL, AnyChar, BeginLine, EndLine, BeginText, EndText,
    WordBoundary, NoWordBoundary, Capture, Star, Plus, Quest, Repeat, Concat, Alternate,
    Pseudo = 128, LeftParen = Pseudo, VerticalBar,
}

[Flags]
internal enum ParseFlags : ushort
{
    None = 0,
    FoldCase = 1, Literal = 2, ClassNL = 4, DotNL = 8, OneLine = 16, NonGreedy = 32, PerlX = 64, UnicodeGroups = 128,
    WasDollar = 256, Simple = 512,
    Perl = ClassNL | OneLine | PerlX | UnicodeGroups,
}

/// <summary>syntax.Regexp: a node of the parse tree.</summary>
internal sealed class Regexp
{
    public Op Op;
    public ParseFlags Flags;
    public List<Regexp> Sub = [];
    public List<int> Rune = [];
    public int Min, Max, Cap;
    public string Name = "";

    public void Reset()
    {
        Op = 0;
        Flags = 0;
        Sub = [];
        Rune = [];
        Min = Max = Cap = 0;
        Name = "";
    }

    /// <summary>Regexp.Equal: identical structure.</summary>
    public bool Equal(Regexp? y)
    {
        if (y is null) return false;
        if (Op != y.Op) return false;
        switch (Op)
        {
            case Op.EndText:
                if ((Flags & ParseFlags.WasDollar) != (y.Flags & ParseFlags.WasDollar)) return false;
                break;
            case Op.Literal or Op.CharClass:
                return (Flags & ParseFlags.FoldCase) == (y.Flags & ParseFlags.FoldCase) && Rune.SequenceEqual(y.Rune);
            case Op.Alternate or Op.Concat:
                if (Sub.Count != y.Sub.Count) return false;
                for (var i = 0; i < Sub.Count; i++)
                    if (!Sub[i].Equal(y.Sub[i])) return false;
                return true;
            case Op.Star or Op.Plus or Op.Quest:
                if ((Flags & ParseFlags.NonGreedy) != (y.Flags & ParseFlags.NonGreedy) || !Sub[0].Equal(y.Sub[0])) return false;
                break;
            case Op.Repeat:
                if ((Flags & ParseFlags.NonGreedy) != (y.Flags & ParseFlags.NonGreedy) || Min != y.Min || Max != y.Max || !Sub[0].Equal(y.Sub[0])) return false;
                break;
            case Op.Capture:
                if (Cap != y.Cap || Name != y.Name || !Sub[0].Equal(y.Sub[0])) return false;
                break;
        }
        return true;
    }
}

/// <summary>syntax.Error: "error parsing regexp: CODE: `EXPR`".</summary>
internal sealed class GoRegexpException(string code, string expr) : Exception("error parsing regexp: " + code + ": `" + expr + "`")
{
    public string Code { get; } = code;
    public string Expr { get; } = expr;
}

internal sealed class GoRegexpParser
{
    internal const string ErrInvalidCharClass = "invalid character class";
    internal const string ErrInvalidCharRange = "invalid character class range";
    internal const string ErrInvalidEscape = "invalid escape sequence";
    internal const string ErrInvalidNamedCapture = "invalid named capture";
    internal const string ErrInvalidPerlOp = "invalid or unsupported Perl syntax";
    internal const string ErrInvalidRepeatOp = "invalid nested repetition operator";
    internal const string ErrInvalidRepeatSize = "invalid repeat count";
    internal const string ErrInvalidUTF8 = "invalid UTF-8";
    internal const string ErrMissingBracket = "missing closing ]";
    internal const string ErrMissingParen = "missing closing )";
    internal const string ErrMissingRepeatArgument = "missing argument to repetition operator";
    internal const string ErrTrailingBackslash = "trailing backslash at end of expression";
    internal const string ErrUnexpectedParen = "unexpected )";
    internal const string ErrNestingDepth = "expression nests too deeply";
    internal const string ErrLarge = "expression too large";

    private const int MaxHeight = 1000;
    private const long MaxSize = (128L << 20) / 40;
    private const int MaxRunes = (128 << 20) / 4;
    private const int MinFold = 0x0041, MaxFold = 0x1e943;
    private const int MaxRune = GoUnicode.MaxRune;

    private sealed class LimitException(string code) : Exception(code)
    {
        public string Code { get; } = code;
    }

    private readonly byte[] _s;
    private ParseFlags _flags;
    private readonly List<Regexp> _stack = [];
    private readonly Stack<Regexp> _free = new();
    private int _numCap;
    private readonly string _wholeRegexp;
    private int _numRegexp, _numRunes;
    private long _repeats;
    private Dictionary<Regexp, int>? _height;
    private Dictionary<Regexp, long>? _size;

    private GoRegexpParser(string s, ParseFlags flags)
    {
        _s = Encoding.UTF8.GetBytes(s);
        _wholeRegexp = s;
        _flags = flags;
    }

    private string Str(int from, int to) => Encoding.UTF8.GetString(_s, from, to - from);

    private GoRegexpException Error(string code, int from, int to) => new(code, Str(from, to));

    /// <summary>syntax.Parse.</summary>
    public static Regexp Parse(string s, ParseFlags flags)
    {
        if ((flags & ParseFlags.Literal) != 0)
        {
            // literalRegexp, the trivial parser for a literal string (its checkUTF8 can't fail on a .NET string: a
            // lone surrogate reads as U+FFFD, as it reaches Go from JavaScript)
            var literal = new Regexp { Op = Op.Literal, Flags = flags };
            foreach (var r in s.EnumerateRunes()) literal.Rune.Add(r.Value);
            return literal;
        }
        var p = new GoRegexpParser(s, flags);
        try
        {
            return p.Run();
        }
        catch (LimitException ex)
        {
            throw new GoRegexpException(ex.Code, s);
        }
    }

    private Regexp NewRegexp(Op op)
    {
        Regexp re;
        if (_free.Count > 0)
        {
            re = _free.Pop();
            re.Reset();
        }
        else
        {
            re = new Regexp();
            _numRegexp++;
        }
        re.Op = op;
        return re;
    }

    private void Reuse(Regexp re)
    {
        _height?.Remove(re);
        _free.Push(re);
    }

    private void CheckLimits(Regexp re)
    {
        if (_numRunes > MaxRunes) throw new LimitException(ErrLarge);
        CheckSize(re);
        CheckHeight(re);
    }

    private void CheckSize(Regexp re)
    {
        if (_size is null)
        {
            if (_repeats == 0) _repeats = 1;
            if (re.Op == Op.Repeat)
            {
                var n = re.Max;
                if (n == -1) n = re.Min;
                if (n <= 0) n = 1;
                if (n > MaxSize / _repeats) _repeats = MaxSize;
                else _repeats *= n;
            }
            if (_numRegexp < MaxSize / _repeats) return;
            _size = new Dictionary<Regexp, long>(ReferenceEqualityComparer.Instance);
            foreach (var r in _stack) CheckSize(r);
        }
        if (CalcSize(re, true) > MaxSize) throw new LimitException(ErrLarge);
    }

    private long CalcSize(Regexp re, bool force)
    {
        if (!force && _size!.TryGetValue(re, out var cached)) return cached;
        long size = 0;
        switch (re.Op)
        {
            case Op.Literal:
                size = re.Rune.Count;
                break;
            case Op.Capture or Op.Star:
                size = 2 + CalcSize(re.Sub[0], false);
                break;
            case Op.Plus or Op.Quest:
                size = 1 + CalcSize(re.Sub[0], false);
                break;
            case Op.Concat:
                foreach (var sub in re.Sub) size += CalcSize(sub, false);
                break;
            case Op.Alternate:
                foreach (var sub in re.Sub) size += CalcSize(sub, false);
                if (re.Sub.Count > 1) size += re.Sub.Count - 1;
                break;
            case Op.Repeat:
                var subSize = CalcSize(re.Sub[0], false);
                if (re.Max == -1)
                {
                    size = re.Min == 0 ? 2 + subSize : 1 + re.Min * subSize;
                    break;
                }
                size = re.Max * subSize + (re.Max - re.Min);
                break;
        }
        size = Math.Max(1, size);
        _size![re] = size;
        return size;
    }

    private void CheckHeight(Regexp re)
    {
        if (_numRegexp < MaxHeight) return;
        if (_height is null)
        {
            _height = new Dictionary<Regexp, int>(ReferenceEqualityComparer.Instance);
            foreach (var r in _stack) CheckHeight(r);
        }
        if (CalcHeight(re, true) > MaxHeight) throw new LimitException(ErrNestingDepth);
    }

    private int CalcHeight(Regexp re, bool force)
    {
        if (!force && _height!.TryGetValue(re, out var cached)) return cached;
        var h = 1;
        foreach (var sub in re.Sub)
        {
            var hsub = CalcHeight(sub, false);
            if (h < 1 + hsub) h = 1 + hsub;
        }
        _height![re] = h;
        return h;
    }

    // ---- parse stack ----

    private Regexp? Push(Regexp re)
    {
        _numRunes += re.Rune.Count;
        if (re.Op == Op.CharClass && re.Rune.Count == 2 && re.Rune[0] == re.Rune[1])
        {
            // a single rune
            if (MaybeConcat(re.Rune[0], _flags & ~ParseFlags.FoldCase)) return null;
            re.Op = Op.Literal;
            re.Rune = [re.Rune[0]];
            re.Flags = _flags & ~ParseFlags.FoldCase;
        }
        else if ((re.Op == Op.CharClass && re.Rune.Count == 4 && re.Rune[0] == re.Rune[1] && re.Rune[2] == re.Rune[3] &&
                  GoUnicode.SimpleFold(re.Rune[0]) == re.Rune[2] && GoUnicode.SimpleFold(re.Rune[2]) == re.Rune[0]) ||
                 (re.Op == Op.CharClass && re.Rune.Count == 2 && re.Rune[0] + 1 == re.Rune[1] &&
                  GoUnicode.SimpleFold(re.Rune[0]) == re.Rune[1] && GoUnicode.SimpleFold(re.Rune[1]) == re.Rune[0]))
        {
            // a case-insensitive rune like [Aa] or [Δδ]
            if (MaybeConcat(re.Rune[0], _flags | ParseFlags.FoldCase)) return null;
            re.Op = Op.Literal;
            re.Rune = [re.Rune[0]];
            re.Flags = _flags | ParseFlags.FoldCase;
        }
        else MaybeConcat(-1, 0);
        _stack.Add(re);
        CheckLimits(re);
        return re;
    }

    private bool MaybeConcat(int r, ParseFlags flags)
    {
        var n = _stack.Count;
        if (n < 2) return false;
        var re1 = _stack[n - 1];
        var re2 = _stack[n - 2];
        if (re1.Op != Op.Literal || re2.Op != Op.Literal || (re1.Flags & ParseFlags.FoldCase) != (re2.Flags & ParseFlags.FoldCase)) return false;
        re2.Rune.AddRange(re1.Rune);
        if (r >= 0)
        {
            re1.Rune = [r];
            re1.Flags = flags;
            return true;
        }
        _stack.RemoveAt(n - 1);
        Reuse(re1);
        return false;
    }

    private void Literal(int r)
    {
        var re = NewRegexp(Op.Literal);
        re.Flags = _flags;
        if ((_flags & ParseFlags.FoldCase) != 0) r = MinFoldRune(r);
        re.Rune = [r];
        Push(re);
    }

    private static int MinFoldRune(int r)
    {
        if (r < MinFold || r > MaxFold) return r;
        var m = r;
        var r0 = r;
        for (r = GoUnicode.SimpleFold(r); r != r0; r = GoUnicode.SimpleFold(r)) m = Math.Min(m, r);
        return m;
    }

    private Regexp? PushOp(Op op)
    {
        var re = NewRegexp(op);
        re.Flags = _flags;
        return Push(re);
    }

    // repeat: before is where the operator starts, after where the text after it starts; lastRepeat (or -1) is where
    // the previous repetition operator started, if this one directly follows it. Returns the new after.
    private int Repeat(Op op, int min, int max, int before, int after, int lastRepeat)
    {
        var flags = _flags;
        if ((_flags & ParseFlags.PerlX) != 0)
        {
            if (after < _s.Length && _s[after] == '?')
            {
                after++;
                flags ^= ParseFlags.NonGreedy;
            }
            if (lastRepeat >= 0) throw Error(ErrInvalidRepeatOp, lastRepeat, after);
        }
        var n = _stack.Count;
        if (n == 0) throw Error(ErrMissingRepeatArgument, before, after);
        var sub = _stack[n - 1];
        if (sub.Op >= Op.Pseudo) throw Error(ErrMissingRepeatArgument, before, after);
        var re = NewRegexp(op);
        re.Min = min;
        re.Max = max;
        re.Flags = flags;
        re.Sub = [sub];
        _stack[n - 1] = re;
        CheckLimits(re);
        if (op == Op.Repeat && (min >= 2 || max >= 2) && !RepeatIsValid(re, 1000)) throw Error(ErrInvalidRepeatSize, before, after);
        return after;
    }

    private static bool RepeatIsValid(Regexp re, int n)
    {
        if (re.Op == Op.Repeat)
        {
            var m = re.Max;
            if (m == 0) return true;
            if (m < 0) m = re.Min;
            if (m > n) return false;
            if (m > 0) n /= m;
        }
        foreach (var sub in re.Sub)
            if (!RepeatIsValid(sub, n)) return false;
        return true;
    }

    private Regexp? Concat()
    {
        MaybeConcat(-1, 0);
        var i = _stack.Count;
        while (i > 0 && _stack[i - 1].Op < Op.Pseudo) i--;
        var subs = _stack.GetRange(i, _stack.Count - i);
        _stack.RemoveRange(i, _stack.Count - i);
        if (subs.Count == 0) return Push(NewRegexp(Op.EmptyMatch));
        return Push(Collapse(subs, Op.Concat));
    }

    private Regexp? Alternate()
    {
        var i = _stack.Count;
        while (i > 0 && _stack[i - 1].Op < Op.Pseudo) i--;
        var subs = _stack.GetRange(i, _stack.Count - i);
        _stack.RemoveRange(i, _stack.Count - i);
        if (subs.Count > 0) CleanAlt(subs[^1]);
        if (subs.Count == 0) return Push(NewRegexp(Op.NoMatch));
        return Push(Collapse(subs, Op.Alternate));
    }

    private static void CleanAlt(Regexp re)
    {
        if (re.Op != Op.CharClass) return;
        CleanClass(re.Rune);
        if (re.Rune.Count == 2 && re.Rune[0] == 0 && re.Rune[1] == MaxRune)
        {
            re.Rune = [];
            re.Op = Op.AnyChar;
            return;
        }
        if (re.Rune.Count == 4 && re.Rune[0] == 0 && re.Rune[1] == '\n' - 1 && re.Rune[2] == '\n' + 1 && re.Rune[3] == MaxRune)
        {
            re.Rune = [];
            re.Op = Op.AnyCharNotNL;
        }
    }

    private Regexp Collapse(List<Regexp> subs, Op op)
    {
        if (subs.Count == 1) return subs[0];
        var re = NewRegexp(op);
        re.Sub = [];
        foreach (var sub in subs)
        {
            if (sub.Op == op)
            {
                re.Sub.AddRange(sub.Sub);
                Reuse(sub);
            }
            else re.Sub.Add(sub);
        }
        if (op == Op.Alternate)
        {
            re.Sub = Factor(re.Sub);
            if (re.Sub.Count == 1)
            {
                var old = re;
                re = re.Sub[0];
                Reuse(old);
            }
        }
        return re;
    }

    // factor: common literal prefixes, then common simple leading pieces, then runs of single characters merged into
    // one class, then runs of empty matches.
    private List<Regexp> Factor(List<Regexp> sub)
    {
        if (sub.Count < 2) return sub;

        // Round 1: common literal prefixes.
        List<int>? str = null;
        ParseFlags strflags = 0;
        var start = 0;
        var output = new List<Regexp>();
        for (var i = 0; i <= sub.Count; i++)
        {
            List<int>? istr = null;
            ParseFlags iflags = 0;
            if (i < sub.Count)
            {
                (istr, iflags) = LeadingString(sub[i]);
                if (iflags == strflags)
                {
                    var same = 0;
                    var strLen = str?.Count ?? 0;
                    while (same < strLen && same < (istr?.Count ?? 0) && str![same] == istr![same]) same++;
                    if (same > 0)
                    {
                        str = str!.GetRange(0, same);
                        continue;
                    }
                }
            }
            if (i == start) { }
            else if (i == start + 1) output.Add(sub[start]);
            else
            {
                var prefix = NewRegexp(Op.Literal);
                prefix.Flags = strflags;
                prefix.Rune = [.. str!];
                for (var j = start; j < i; j++)
                {
                    sub[j] = RemoveLeadingString(sub[j], str!.Count);
                    CheckLimits(sub[j]);
                }
                var suffix = Collapse(sub.GetRange(start, i - start), Op.Alternate);
                var re = NewRegexp(Op.Concat);
                re.Sub = [prefix, suffix];
                output.Add(re);
            }
            start = i;
            str = istr is null ? null : [.. istr];
            strflags = iflags;
        }
        sub = output;

        // Round 2: common simple leading pieces (a class, or a fixed repeat of one).
        start = 0;
        output = [];
        Regexp? first = null;
        for (var i = 0; i <= sub.Count; i++)
        {
            Regexp? ifirst = null;
            if (i < sub.Count)
            {
                ifirst = LeadingRegexp(sub[i]);
                if (first is not null && first.Equal(ifirst) &&
                    (IsCharClass(first) || (first.Op == Op.Repeat && first.Min == first.Max && IsCharClass(first.Sub[0]))))
                    continue;
            }
            if (i == start) { }
            else if (i == start + 1) output.Add(sub[start]);
            else
            {
                var prefix = first!;
                for (var j = start; j < i; j++)
                {
                    var reuse = j != start;
                    sub[j] = RemoveLeadingRegexp(sub[j], reuse);
                    CheckLimits(sub[j]);
                }
                var suffix = Collapse(sub.GetRange(start, i - start), Op.Alternate);
                var re = NewRegexp(Op.Concat);
                re.Sub = [prefix, suffix];
                output.Add(re);
            }
            start = i;
            first = ifirst;
        }
        sub = output;

        // Round 3: runs of single literals or classes become one class.
        start = 0;
        output = [];
        for (var i = 0; i <= sub.Count; i++)
        {
            if (i < sub.Count && IsCharClass(sub[i])) continue;
            if (i == start) { }
            else if (i == start + 1) output.Add(sub[start]);
            else
            {
                var max = start;
                for (var j = start + 1; j < i; j++)
                    if (sub[max].Op < sub[j].Op || (sub[max].Op == sub[j].Op && sub[max].Rune.Count < sub[j].Rune.Count)) max = j;
                (sub[start], sub[max]) = (sub[max], sub[start]);
                for (var j = start + 1; j < i; j++)
                {
                    MergeCharClass(sub[start], sub[j]);
                    Reuse(sub[j]);
                }
                CleanAlt(sub[start]);
                output.Add(sub[start]);
            }
            if (i < sub.Count) output.Add(sub[i]);
            start = i + 1;
        }
        sub = output;

        // Round 4: runs of empty matches become one.
        output = [];
        for (var i = 0; i < sub.Count; i++)
        {
            if (i + 1 < sub.Count && sub[i].Op == Op.EmptyMatch && sub[i + 1].Op == Op.EmptyMatch) continue;
            output.Add(sub[i]);
        }
        return output;
    }

    private static (List<int>?, ParseFlags) LeadingString(Regexp re)
    {
        if (re.Op == Op.Concat && re.Sub.Count > 0) re = re.Sub[0];
        if (re.Op != Op.Literal) return (null, 0);
        return (re.Rune, re.Flags & ParseFlags.FoldCase);
    }

    private Regexp RemoveLeadingString(Regexp re, int n)
    {
        if (re.Op == Op.Concat && re.Sub.Count > 0)
        {
            var sub = RemoveLeadingString(re.Sub[0], n);
            re.Sub[0] = sub;
            if (sub.Op == Op.EmptyMatch)
            {
                Reuse(sub);
                switch (re.Sub.Count)
                {
                    case 0 or 1:
                        re.Op = Op.EmptyMatch;
                        re.Sub = [];
                        break;
                    case 2:
                        var old = re;
                        re = re.Sub[1];
                        Reuse(old);
                        break;
                    default:
                        re.Sub.RemoveAt(0);
                        break;
                }
            }
            return re;
        }
        if (re.Op == Op.Literal)
        {
            re.Rune.RemoveRange(0, Math.Min(n, re.Rune.Count));
            if (re.Rune.Count == 0) re.Op = Op.EmptyMatch;
        }
        return re;
    }

    private static Regexp? LeadingRegexp(Regexp re)
    {
        if (re.Op == Op.EmptyMatch) return null;
        if (re.Op == Op.Concat && re.Sub.Count > 0)
        {
            var sub = re.Sub[0];
            return sub.Op == Op.EmptyMatch ? null : sub;
        }
        return re;
    }

    private Regexp RemoveLeadingRegexp(Regexp re, bool reuse)
    {
        if (re.Op == Op.Concat && re.Sub.Count > 0)
        {
            if (reuse) Reuse(re.Sub[0]);
            re.Sub.RemoveAt(0);
            switch (re.Sub.Count)
            {
                case 0:
                    re.Op = Op.EmptyMatch;
                    re.Sub = [];
                    break;
                case 1:
                    var old = re;
                    re = re.Sub[0];
                    Reuse(old);
                    break;
            }
            return re;
        }
        if (reuse) Reuse(re);
        return NewRegexp(Op.EmptyMatch);
    }

    // ---- parsing ----

    private Regexp Run()
    {
        var t = 0;
        var lastRepeat = -1;
        while (t < _s.Length)
        {
            var repeat = -1;
            switch (_s[t])
            {
                default:
                {
                    var (c, next) = NextRune(t);
                    t = next;
                    Literal(c);
                    break;
                }
                case (byte)'(':
                    if ((_flags & ParseFlags.PerlX) != 0 && t + 1 < _s.Length && _s[t + 1] == '?')
                    {
                        t = ParsePerlFlags(t);
                        break;
                    }
                    _numCap++;
                    PushOp(Op.LeftParen)!.Cap = _numCap;
                    t++;
                    break;
                case (byte)'|':
                    ParseVerticalBar();
                    t++;
                    break;
                case (byte)')':
                    ParseRightParen();
                    t++;
                    break;
                case (byte)'^':
                    PushOp((_flags & ParseFlags.OneLine) != 0 ? Op.BeginText : Op.BeginLine);
                    t++;
                    break;
                case (byte)'$':
                    if ((_flags & ParseFlags.OneLine) != 0) PushOp(Op.EndText)!.Flags |= ParseFlags.WasDollar;
                    else PushOp(Op.EndLine);
                    t++;
                    break;
                case (byte)'.':
                    PushOp((_flags & ParseFlags.DotNL) != 0 ? Op.AnyChar : Op.AnyCharNotNL);
                    t++;
                    break;
                case (byte)'[':
                    t = ParseClass(t);
                    break;
                case (byte)'*' or (byte)'+' or (byte)'?':
                {
                    var before = t;
                    var op = _s[t] switch { (byte)'*' => Op.Star, (byte)'+' => Op.Plus, _ => Op.Quest };
                    var after = Repeat(op, 0, 0, before, t + 1, lastRepeat);
                    repeat = before;
                    t = after;
                    break;
                }
                case (byte)'{':
                {
                    var before = t;
                    var (min, max, after, ok) = ParseRepeat(t);
                    if (!ok)
                    {
                        // a { that doesn't start a repetition is a literal
                        Literal('{');
                        t++;
                        break;
                    }
                    if (min < 0 || min > 1000 || max > 1000 || (max >= 0 && min > max)) throw Error(ErrInvalidRepeatSize, before, after);
                    after = Repeat(Op.Repeat, min, max, before, after, lastRepeat);
                    repeat = before;
                    t = after;
                    break;
                }
                case (byte)'\\':
                    t = ParseBackslash(t);
                    break;
            }
            lastRepeat = repeat;
        }
        Concat();
        if (SwapVerticalBar()) _stack.RemoveAt(_stack.Count - 1);
        Alternate();
        if (_stack.Count != 1) throw new GoRegexpException(ErrMissingParen, _wholeRegexp);
        return _stack[0];
    }

    private int ParseBackslash(int t)
    {
        if ((_flags & ParseFlags.PerlX) != 0 && t + 1 < _s.Length)
        {
            switch (_s[t + 1])
            {
                case (byte)'A':
                    PushOp(Op.BeginText);
                    return t + 2;
                case (byte)'b':
                    PushOp(Op.WordBoundary);
                    return t + 2;
                case (byte)'B':
                    PushOp(Op.NoWordBoundary);
                    return t + 2;
                case (byte)'C':
                    // any byte: not supported
                    throw Error(ErrInvalidEscape, t, t + 2);
                case (byte)'Q':
                {
                    // \Q ... \E: literal text
                    var from = t + 2;
                    var end = IndexOf(from, "\\E"u8);
                    var litEnd = end < 0 ? _s.Length : end;
                    var next = end < 0 ? _s.Length : end + 2;
                    var lit = from;
                    while (lit < litEnd)
                    {
                        var (c, rest) = NextRune(lit, litEnd);
                        Literal(c);
                        lit = rest;
                    }
                    return next;
                }
                case (byte)'z':
                    PushOp(Op.EndText);
                    return t + 2;
            }
        }

        var re = NewRegexp(Op.CharClass);
        re.Flags = _flags;

        // a Unicode class like \p{Han}
        if (t + 1 < _s.Length && _s[t + 1] is (byte)'p' or (byte)'P')
        {
            var (r, rest) = ParseUnicodeClass(t, []);
            if (r is not null)
            {
                re.Rune = r;
                Push(re);
                return rest;
            }
        }

        // a Perl class like \d
        var (pr, prest) = ParsePerlClassEscape(t, []);
        if (pr is not null)
        {
            re.Rune = pr;
            Push(re);
            return prest;
        }
        Reuse(re);

        // a single-character escape
        var (ec, et) = ParseEscape(t);
        Literal(ec);
        return et;
    }

    private int IndexOf(int from, ReadOnlySpan<byte> what)
    {
        var i = _s.AsSpan(from).IndexOf(what);
        return i < 0 ? -1 : from + i;
    }

    private (int Min, int Max, int Next, bool Ok) ParseRepeat(int s)
    {
        if (s >= _s.Length || _s[s] != '{') return (0, 0, 0, false);
        s++;
        var (min, next, ok1) = ParseInt(s);
        if (!ok1) return (0, 0, 0, false);
        s = next;
        if (s >= _s.Length) return (0, 0, 0, false);
        int max;
        if (_s[s] != ',') max = min;
        else
        {
            s++;
            if (s >= _s.Length) return (0, 0, 0, false);
            if (_s[s] == '}') max = -1;
            else
            {
                (max, next, ok1) = ParseInt(s);
                if (!ok1) return (0, 0, 0, false);
                s = next;
                if (max < 0) min = -1; // too big a number
            }
        }
        if (s >= _s.Length || _s[s] != '}') return (0, 0, 0, false);
        return (min, max, s + 1, true);
    }

    private (int N, int Next, bool Ok) ParseInt(int s)
    {
        if (s >= _s.Length || _s[s] < '0' || _s[s] > '9') return (0, s, false);
        // no leading zeros
        if (s + 1 < _s.Length && _s[s] == '0' && _s[s + 1] >= '0' && _s[s + 1] <= '9') return (0, s, false);
        var t = s;
        while (s < _s.Length && _s[s] >= '0' && _s[s] <= '9') s++;
        var n = 0;
        for (var i = t; i < s; i++)
        {
            if (n >= 100_000_000)
            {
                n = -1;
                break;
            }
            n = n * 10 + _s[i] - '0';
        }
        return (n, s, true);
    }

    private int ParsePerlFlags(int s)
    {
        var t = s;
        var len = _s.Length - t;
        var startsWithP = len > 4 && _s[t + 2] == 'P' && _s[t + 3] == '<';
        var startsWithName = len > 3 && _s[t + 2] == '<';
        if (startsWithP || startsWithName)
        {
            var exprStart = startsWithName ? 3 : 4;
            var end = _s.AsSpan(t).IndexOf((byte)'>');
            if (end < 0)
            {
                CheckUtf8(t, _s.Length);
                throw Error(ErrInvalidNamedCapture, s, _s.Length);
            }
            var captureEnd = t + end + 1;
            CheckUtf8(t + exprStart, t + end);
            if (!IsValidCaptureName(Str(t + exprStart, t + end))) throw Error(ErrInvalidNamedCapture, t, captureEnd);
            _numCap++;
            var re = PushOp(Op.LeftParen)!;
            re.Cap = _numCap;
            re.Name = Str(t + exprStart, t + end);
            return captureEnd;
        }

        // a non-capturing group, maybe with flags
        t += 2;
        var flags = _flags;
        var sign = +1;
        var sawFlag = false;
        while (t < _s.Length)
        {
            var (c, next) = NextRune(t);
            t = next;
            switch (c)
            {
                case 'i':
                    flags |= ParseFlags.FoldCase;
                    sawFlag = true;
                    continue;
                case 'm':
                    flags &= ~ParseFlags.OneLine;
                    sawFlag = true;
                    continue;
                case 's':
                    flags |= ParseFlags.DotNL;
                    sawFlag = true;
                    continue;
                case 'U':
                    flags |= ParseFlags.NonGreedy;
                    sawFlag = true;
                    continue;
                case '-':
                    if (sign < 0) break;
                    sign = -1;
                    // invert the flags, so that setting them above clears them; inverted back below
                    flags = ~flags;
                    sawFlag = false;
                    continue;
                case ':' or ')':
                    if (sign < 0)
                    {
                        if (!sawFlag) break;
                        flags = ~flags;
                    }
                    if (c == ':') PushOp(Op.LeftParen);
                    _flags = flags;
                    return t;
            }
            break;
        }
        throw Error(ErrInvalidPerlOp, s, t);
    }

    private static bool IsValidCaptureName(string name)
    {
        if (name.Length == 0) return false;
        foreach (var c in name)
            if (c != '_' && !IsAlnum(c)) return false;
        return true;
    }

    private static bool IsCharClass(Regexp re) =>
        (re.Op == Op.Literal && re.Rune.Count == 1) || re.Op is Op.CharClass or Op.AnyCharNotNL or Op.AnyChar;

    private static bool MatchRune(Regexp re, int r)
    {
        switch (re.Op)
        {
            case Op.Literal:
                return re.Rune.Count == 1 && re.Rune[0] == r;
            case Op.CharClass:
                for (var i = 0; i < re.Rune.Count; i += 2)
                    if (re.Rune[i] <= r && r <= re.Rune[i + 1]) return true;
                return false;
            case Op.AnyCharNotNL:
                return r != '\n';
            case Op.AnyChar:
                return true;
        }
        return false;
    }

    private void ParseVerticalBar()
    {
        Concat();
        if (!SwapVerticalBar()) PushOp(Op.VerticalBar);
    }

    private static void MergeCharClass(Regexp dst, Regexp src)
    {
        switch (dst.Op)
        {
            case Op.AnyChar:
                break;
            case Op.AnyCharNotNL:
                if (MatchRune(src, '\n')) dst.Op = Op.AnyChar;
                break;
            case Op.CharClass:
                if (src.Op == Op.Literal) AppendLiteral(dst.Rune, src.Rune[0], src.Flags);
                else AppendClass(dst.Rune, src.Rune);
                break;
            case Op.Literal:
                if (src.Rune[0] == dst.Rune[0] && src.Flags == dst.Flags) break;
                dst.Op = Op.CharClass;
                var first = dst.Rune[0];
                dst.Rune = [];
                AppendLiteral(dst.Rune, first, dst.Flags);
                AppendLiteral(dst.Rune, src.Rune[0], src.Flags);
                break;
        }
    }

    private bool SwapVerticalBar()
    {
        var n = _stack.Count;
        if (n >= 3 && _stack[n - 2].Op == Op.VerticalBar && IsCharClass(_stack[n - 1]) && IsCharClass(_stack[n - 3]))
        {
            var re1 = _stack[n - 1];
            var re3 = _stack[n - 3];
            if (re1.Op > re3.Op)
            {
                (re1, re3) = (re3, re1);
                _stack[n - 3] = re3;
            }
            MergeCharClass(re3, re1);
            Reuse(re1);
            _stack.RemoveAt(n - 1);
            return true;
        }
        if (n >= 2)
        {
            var re1 = _stack[n - 1];
            var re2 = _stack[n - 2];
            if (re2.Op == Op.VerticalBar)
            {
                if (n >= 3) CleanAlt(_stack[n - 3]);
                _stack[n - 2] = re1;
                _stack[n - 1] = re2;
                return true;
            }
        }
        return false;
    }

    private void ParseRightParen()
    {
        Concat();
        if (SwapVerticalBar()) _stack.RemoveAt(_stack.Count - 1);
        Alternate();
        var n = _stack.Count;
        if (n < 2) throw new GoRegexpException(ErrUnexpectedParen, _wholeRegexp);
        var re1 = _stack[n - 1];
        var re2 = _stack[n - 2];
        _stack.RemoveRange(n - 2, 2);
        if (re2.Op != Op.LeftParen) throw new GoRegexpException(ErrUnexpectedParen, _wholeRegexp);
        _flags = re2.Flags;
        if (re2.Cap == 0) Push(re1);
        else
        {
            re2.Op = Op.Capture;
            re2.Sub = [re1];
            Push(re2);
        }
    }

    private (int Rune, int Next) ParseEscape(int s)
    {
        var t = s + 1;
        if (t >= _s.Length) throw new GoRegexpException(ErrTrailingBackslash, "");
        var (c, next) = NextRune(t);
        t = next;
        switch (c)
        {
            default:
                // escaped punctuation is itself (\_ too)
                if (c < 0x80 && !IsAlnum(c)) return (c, t);
                break;
            case >= '1' and <= '7' when t >= _s.Length || _s[t] < '0' || _s[t] > '7':
                // a single non-zero digit is a back-reference: not supported
                break;
            case >= '0' and <= '7':
            {
                // up to three octal digits
                var r = c - '0';
                for (var i = 1; i < 3; i++)
                {
                    if (t >= _s.Length || _s[t] < '0' || _s[t] > '7') break;
                    r = r * 8 + _s[t] - '0';
                    t++;
                }
                return (r, t);
            }
            case 'x':
            {
                if (t >= _s.Length) break;
                (c, t) = NextRune(t);
                if (c == '{')
                {
                    // any number of hex digits in braces, at least one
                    var nhex = 0;
                    var r = 0;
                    var bad = false;
                    while (true)
                    {
                        if (t >= _s.Length)
                        {
                            bad = true;
                            break;
                        }
                        (c, t) = NextRune(t);
                        if (c == '}') break;
                        var v = Unhex(c);
                        if (v < 0)
                        {
                            bad = true;
                            break;
                        }
                        r = r * 16 + v;
                        if (r > MaxRune)
                        {
                            bad = true;
                            break;
                        }
                        nhex++;
                    }
                    if (bad || nhex == 0) break;
                    return (r, t);
                }
                // two hex digits
                var x = Unhex(c);
                (c, t) = NextRune(t);
                var y = Unhex(c);
                if (x < 0 || y < 0) break;
                return (x * 16 + y, t);
            }
            case 'a':
                return (7, t);
            case 'f':
                return ('\f', t);
            case 'n':
                return ('\n', t);
            case 'r':
                return ('\r', t);
            case 't':
                return ('\t', t);
            case 'v':
                return ('\v', t);
        }
        throw Error(ErrInvalidEscape, s, t);
    }

    private (int Rune, int Next) ParseClassChar(int s, int wholeClass)
    {
        if (s >= _s.Length) throw Error(ErrMissingBracket, wholeClass, _s.Length);
        if (_s[s] == '\\') return ParseEscape(s);
        return NextRune(s);
    }

    private static readonly int[] Code1 = [0x30, 0x39]; // \d
    private static readonly int[] Code2 = [0x9, 0xa, 0xc, 0xd, 0x20, 0x20]; // \s
    private static readonly int[] Code3 = [0x30, 0x39, 0x41, 0x5a, 0x5f, 0x5f, 0x61, 0x7a]; // \w

    private static readonly Dictionary<string, (int Sign, int[] Class)> PerlGroup = new(StringComparer.Ordinal)
    {
        [@"\d"] = (+1, Code1), [@"\D"] = (-1, Code1),
        [@"\s"] = (+1, Code2), [@"\S"] = (-1, Code2),
        [@"\w"] = (+1, Code3), [@"\W"] = (-1, Code3),
    };

    private static readonly Dictionary<string, (int Sign, int[] Class)> PosixGroup = BuildPosix();

    private static Dictionary<string, (int, int[])> BuildPosix()
    {
        var groups = new (string Name, int[] Class)[]
        {
            ("alnum", [0x30, 0x39, 0x41, 0x5a, 0x61, 0x7a]),
            ("alpha", [0x41, 0x5a, 0x61, 0x7a]),
            ("ascii", [0x0, 0x7f]),
            ("blank", [0x9, 0x9, 0x20, 0x20]),
            ("cntrl", [0x0, 0x1f, 0x7f, 0x7f]),
            ("digit", [0x30, 0x39]),
            ("graph", [0x21, 0x7e]),
            ("lower", [0x61, 0x7a]),
            ("print", [0x20, 0x7e]),
            ("punct", [0x21, 0x2f, 0x3a, 0x40, 0x5b, 0x60, 0x7b, 0x7e]),
            ("space", [0x9, 0xd, 0x20, 0x20]),
            ("upper", [0x41, 0x5a]),
            ("word", [0x30, 0x39, 0x41, 0x5a, 0x5f, 0x5f, 0x61, 0x7a]),
            ("xdigit", [0x30, 0x39, 0x41, 0x46, 0x61, 0x66]),
        };
        var d = new Dictionary<string, (int, int[])>(StringComparer.Ordinal);
        foreach (var (name, cls) in groups)
        {
            d["[:" + name + ":]"] = (+1, cls);
            d["[:^" + name + ":]"] = (-1, cls);
        }
        return d;
    }

    private (List<int>? Class, int Next) ParsePerlClassEscape(int s, List<int> r)
    {
        if ((_flags & ParseFlags.PerlX) == 0 || s + 2 > _s.Length || _s[s] != '\\') return (null, s);
        if (!PerlGroup.TryGetValue(Str(s, s + 2), out var g)) return (null, s);
        return (AppendGroup(r, g), s + 2);
    }

    private (List<int>? Class, int Next) ParseNamedClass(int s, List<int> r)
    {
        if (_s.Length - s < 2 || _s[s] != '[' || _s[s + 1] != ':') return (null, s);
        var i = _s.AsSpan(s + 2).IndexOf(":]"u8);
        if (i < 0) return (null, s);
        i += 2;
        var name = Str(s, s + i + 2);
        if (!PosixGroup.TryGetValue(name, out var g)) throw new GoRegexpException(ErrInvalidCharRange, name);
        return (AppendGroup(r, g), s + i + 2);
    }

    private List<int> AppendGroup(List<int> r, (int Sign, int[] Class) g)
    {
        if ((_flags & ParseFlags.FoldCase) == 0)
        {
            if (g.Sign < 0) AppendNegatedClass(r, g.Class);
            else AppendClass(r, g.Class);
            return r;
        }
        var tmp = new List<int>();
        AppendFoldedClass(tmp, g.Class);
        CleanClass(tmp);
        if (g.Sign < 0) AppendNegatedClass(r, tmp);
        else AppendClass(r, tmp);
        return r;
    }

    private static readonly GoUnicode.RangeTable AnyTable = new([0, 0xFFFF, 1, 0x10000, MaxRune, 1]);
    private static readonly GoUnicode.RangeTable AsciiTable = new([0, 0x7F, 1]);
    private static readonly GoUnicode.RangeTable AsciiFoldTable = new([0, 0x7F, 1, 0x017F, 0x017F, 1, 0x212A, 0x212A, 1]);

    private static Dictionary<string, string>? _categoryAliases, _scriptAliases;

    // canonicalName: a leading upper-case letter, then lower case, without underscores, spaces and hyphens
    private static string CanonicalName(string name)
    {
        var b = new StringBuilder(name.Length);
        var first = true;
        foreach (var ch in name)
        {
            var c = ch;
            if (c is '_' or '-' or ' ') continue;
            if (first)
            {
                if (c is >= 'a' and <= 'z') c = (char)(c - 32);
                first = false;
            }
            else if (c is >= 'A' and <= 'Z') c = (char)(c + 32);
            b.Append(c);
        }
        return b.ToString();
    }

    // unicodeTable: the table of a name, the table of what folds into it, and -1 when the result is inverted
    private static (GoUnicode.RangeTable? Tab, GoUnicode.RangeTable? Fold, int Sign) UnicodeTable(string name)
    {
        name = CanonicalName(name);
        switch (name)
        {
            case "Any": return (AnyTable, AnyTable, +1);
            case "Assigned": return (GoUnicode.Category("Cn"), GoUnicode.Category("Cn"), -1);
            case "Ascii": return (AsciiTable, AsciiFoldTable, +1);
            case "Lc": return (GoUnicode.Category("LC"), GoUnicode.FoldCategory("LC"), +1);
        }
        if (GoUnicode.Category(name) is { } t) return (t, GoUnicode.FoldCategory(name), +1);
        if (GoUnicode.Script(name) is { } st) return (st, GoUnicode.FoldScript(name), +1);
        if (_categoryAliases is null)
        {
            var categories = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (alias, actual) in GoUnicode.CategoryAliases) categories[CanonicalName(alias)] = actual;
            var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var script in GoUnicode.ScriptNames) scripts[CanonicalName(script)] = script;
            _scriptAliases = scripts;
            _categoryAliases = categories;
        }
        if (_categoryAliases.TryGetValue(name, out var cat)) return (GoUnicode.Category(cat), GoUnicode.FoldCategory(cat), +1);
        if (_scriptAliases!.TryGetValue(name, out var scr)) return (GoUnicode.Script(scr), GoUnicode.FoldScript(scr), +1);
        return (null, null, 0);
    }

    private (List<int>? Class, int Next) ParseUnicodeClass(int s, List<int> r)
    {
        if ((_flags & ParseFlags.UnicodeGroups) == 0 || _s.Length - s < 2 || _s[s] != '\\' || (_s[s + 1] != 'p' && _s[s + 1] != 'P'))
            return (null, s);
        var sign = _s[s + 1] == 'P' ? -1 : +1;
        var (c, t) = NextRune(s + 2);
        int seqEnd;
        string name;
        if (c != '{')
        {
            // a one-letter name
            seqEnd = t;
            name = Str(s + 2, seqEnd);
        }
        else
        {
            var end = _s.AsSpan(s).IndexOf((byte)'}');
            if (end < 0)
            {
                CheckUtf8(s, _s.Length);
                throw Error(ErrInvalidCharRange, s, _s.Length);
            }
            seqEnd = s + end + 1;
            t = seqEnd;
            CheckUtf8(s + 3, s + end);
            name = Str(s + 3, s + end);
        }
        // \p{^Han} is \P{Han}
        if (name.Length > 0 && name[0] == '^')
        {
            sign = -sign;
            name = name[1..];
        }
        var (tab, fold, tsign) = UnicodeTable(name);
        if (tab is null) throw Error(ErrInvalidCharRange, s, seqEnd);
        if (tsign < 0) sign = -sign;
        if ((_flags & ParseFlags.FoldCase) == 0 || fold is null)
        {
            if (sign > 0) AppendTable(r, tab);
            else AppendNegatedTable(r, tab);
        }
        else
        {
            var tmp = new List<int>();
            AppendTable(tmp, tab);
            AppendTable(tmp, fold);
            CleanClass(tmp);
            if (sign > 0) AppendClass(r, tmp);
            else AppendNegatedClass(r, tmp);
        }
        return (r, t);
    }

    private int ParseClass(int s)
    {
        var t = s + 1; // [
        var re = NewRegexp(Op.CharClass);
        re.Flags = _flags;
        var cls = new List<int>();
        var sign = +1;
        if (t < _s.Length && _s[t] == '^')
        {
            sign = -1;
            t++;
            // a class that doesn't match \n gets it here, so the negation below leaves it out
            if ((_flags & ParseFlags.ClassNL) == 0) cls.AddRange(['\n', '\n']);
        }
        var first = true; // ] and - are fine as the first character
        while (t >= _s.Length || _s[t] != ']' || first)
        {
            // POSIX: - only first or last. Perl: anywhere.
            if (t < _s.Length && _s[t] == '-' && (_flags & ParseFlags.PerlX) == 0 && !first && (_s.Length - t == 1 || _s[t + 1] != ']'))
            {
                var size = t + 1 < _s.Length ? System.Text.Rune.DecodeFromUtf8(_s.AsSpan(t + 1), out _, out var n) == System.Buffers.OperationStatus.Done ? n : 1 : 0;
                throw Error(ErrInvalidCharRange, t, t + 1 + size);
            }
            first = false;

            // a POSIX class like [:alnum:]
            if (_s.Length - t > 2 && _s[t] == '[' && _s[t + 1] == ':')
            {
                var (ncls, nt) = ParseNamedClass(t, cls);
                if (ncls is not null)
                {
                    cls = ncls;
                    t = nt;
                    continue;
                }
            }

            // a Unicode class like \p{Han}
            var (ucls, ut) = ParseUnicodeClass(t, cls);
            if (ucls is not null)
            {
                cls = ucls;
                t = ut;
                continue;
            }

            // a Perl class like \d
            var (pcls, pt) = ParsePerlClassEscape(t, cls);
            if (pcls is not null)
            {
                cls = pcls;
                t = pt;
                continue;
            }

            // a character or a range
            var rng = t;
            int lo, hi;
            (lo, t) = ParseClassChar(t, s);
            hi = lo;
            // [a-] is a or -
            if (_s.Length - t >= 2 && _s[t] == '-' && _s[t + 1] != ']')
            {
                t++;
                (hi, t) = ParseClassChar(t, s);
                if (hi < lo) throw Error(ErrInvalidCharRange, rng, t);
            }
            if ((_flags & ParseFlags.FoldCase) == 0) AppendRange(cls, lo, hi);
            else AppendFoldedRange(cls, lo, hi);
        }
        t++; // ]
        CleanClass(cls);
        if (sign < 0) NegateClass(cls);
        re.Rune = cls;
        Push(re);
        return t;
    }

    // ---- classes: lists of lo, hi pairs ----

    /// <summary>cleanClass: sorts the ranges (lo ascending, hi descending) and merges overlapping and abutting ones.</summary>
    internal static void CleanClass(List<int> r)
    {
        var pairs = new (int Lo, int Hi)[r.Count / 2];
        for (var i = 0; i < pairs.Length; i++) pairs[i] = (r[i * 2], r[i * 2 + 1]);
        Array.Sort(pairs, (a, b) => a.Lo != b.Lo ? a.Lo.CompareTo(b.Lo) : b.Hi.CompareTo(a.Hi));
        r.Clear();
        foreach (var (lo, hi) in pairs)
        {
            if (r.Count >= 2 && lo <= r[^1] + 1)
            {
                if (hi > r[^1]) r[^1] = hi;
                continue;
            }
            r.Add(lo);
            r.Add(hi);
        }
    }

    private static void AppendLiteral(List<int> r, int x, ParseFlags flags)
    {
        if ((flags & ParseFlags.FoldCase) != 0) AppendFoldedRange(r, x, x);
        else AppendRange(r, x, x);
    }

    private static void AppendRange(List<int> r, int lo, int hi)
    {
        // widen the last or next-to-last range when it overlaps or abuts
        var n = r.Count;
        for (var i = 2; i <= 4; i += 2)
        {
            if (n < i) continue;
            int rlo = r[n - i], rhi = r[n - i + 1];
            if (lo <= rhi + 1 && rlo <= hi + 1)
            {
                if (lo < rlo) r[n - i] = lo;
                if (hi > rhi) r[n - i + 1] = hi;
                return;
            }
        }
        r.Add(lo);
        r.Add(hi);
    }

    private static void AppendFoldedRange(List<int> r, int lo, int hi)
    {
        if (lo <= MinFold && hi >= MaxFold)
        {
            AppendRange(r, lo, hi);
            return;
        }
        if (hi < MinFold || lo > MaxFold)
        {
            AppendRange(r, lo, hi);
            return;
        }
        if (lo < MinFold)
        {
            AppendRange(r, lo, MinFold - 1);
            lo = MinFold;
        }
        if (hi > MaxFold)
        {
            AppendRange(r, MaxFold + 1, hi);
            hi = MaxFold;
        }
        for (var c = lo; c <= hi; c++)
        {
            AppendRange(r, c, c);
            for (var f = GoUnicode.SimpleFold(c); f != c; f = GoUnicode.SimpleFold(f)) AppendRange(r, f, f);
        }
    }

    private static void AppendClass(List<int> r, IReadOnlyList<int> x)
    {
        for (var i = 0; i < x.Count; i += 2) AppendRange(r, x[i], x[i + 1]);
    }

    private static void AppendFoldedClass(List<int> r, IReadOnlyList<int> x)
    {
        for (var i = 0; i < x.Count; i += 2) AppendFoldedRange(r, x[i], x[i + 1]);
    }

    private static void AppendNegatedClass(List<int> r, IReadOnlyList<int> x)
    {
        var nextLo = 0;
        for (var i = 0; i < x.Count; i += 2)
        {
            int lo = x[i], hi = x[i + 1];
            if (nextLo <= lo - 1) AppendRange(r, nextLo, lo - 1);
            nextLo = hi + 1;
        }
        if (nextLo <= MaxRune) AppendRange(r, nextLo, MaxRune);
    }

    private static void AppendTable(List<int> r, GoUnicode.RangeTable x)
    {
        var t = x.Ranges;
        for (var i = 0; i < t.Length; i += 3)
        {
            int lo = t[i], hi = t[i + 1], stride = t[i + 2];
            if (stride == 1)
            {
                AppendRange(r, lo, hi);
                continue;
            }
            for (var c = lo; c <= hi; c += stride) AppendRange(r, c, c);
        }
    }

    private static void AppendNegatedTable(List<int> r, GoUnicode.RangeTable x)
    {
        var nextLo = 0;
        var t = x.Ranges;
        for (var i = 0; i < t.Length; i += 3)
        {
            int lo = t[i], hi = t[i + 1], stride = t[i + 2];
            if (stride == 1)
            {
                if (nextLo <= lo - 1) AppendRange(r, nextLo, lo - 1);
                nextLo = hi + 1;
                continue;
            }
            for (var c = lo; c <= hi; c += stride)
            {
                if (nextLo <= c - 1) AppendRange(r, nextLo, c - 1);
                nextLo = c + 1;
            }
        }
        if (nextLo <= MaxRune) AppendRange(r, nextLo, MaxRune);
    }

    private static void NegateClass(List<int> r)
    {
        var result = new List<int>(r.Count + 2);
        var nextLo = 0;
        for (var i = 0; i < r.Count; i += 2)
        {
            int lo = r[i], hi = r[i + 1];
            if (nextLo <= lo - 1)
            {
                result.Add(nextLo);
                result.Add(lo - 1);
            }
            nextLo = hi + 1;
        }
        if (nextLo <= MaxRune)
        {
            result.Add(nextLo);
            result.Add(MaxRune);
        }
        r.Clear();
        r.AddRange(result);
    }

    // ---- UTF-8 ----

    private void CheckUtf8(int from, int to)
    {
        var s = from;
        while (s < to)
        {
            if (System.Text.Rune.DecodeFromUtf8(_s.AsSpan(s, to - s), out _, out var n) != System.Buffers.OperationStatus.Done)
                throw Error(ErrInvalidUTF8, s, _s.Length);
            s += n;
        }
    }

    // nextRune: the rune at s and where the next starts; at the end, Go's RuneError of size 0
    private (int Rune, int Next) NextRune(int s, int end = -1)
    {
        if (end < 0) end = _s.Length;
        if (s >= end) return (0xFFFD, s);
        if (System.Text.Rune.DecodeFromUtf8(_s.AsSpan(s, end - s), out var rune, out var n) != System.Buffers.OperationStatus.Done)
            throw Error(ErrInvalidUTF8, s, _s.Length);
        return (rune.Value, s + n);
    }

    private static bool IsAlnum(int c) => c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    private static int Unhex(int c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };
}
