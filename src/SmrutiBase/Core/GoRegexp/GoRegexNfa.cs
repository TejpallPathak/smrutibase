namespace SmrutiBase.GoRegexp;

/// <summary>
/// Go's answer to "does this pattern match somewhere in the text", without .NET's Regex: all ways through the pattern are
/// followed at the same time, one character after the other (Thompson's method, as Go's own machine works), so the time
/// grows with the text times the pattern and never explodes. It takes the patterns that .NET can't be trusted with:
/// a repeated part that can be empty, such as (b+|)+, and \b, whose ASCII meaning .NET has only in its backtracking engine.
/// </summary>
internal sealed class GoRegexNfa
{
    private enum Kind : byte { Rune, Split, Look, Match }

    /// <summary>One instruction: a character of a class, two ways to go on, or something that must hold here.</summary>
    private struct Step
    {
        public Kind Kind;
        public Op Look;
        public int Next, Other;
        public int[] Ranges; // pairs, sorted by the parser or a letter's cases
    }

    private readonly List<Step> _steps = [];
    private readonly int _start;

    public GoRegexNfa(Regexp tree)
    {
        var end = Add(new Step { Kind = Kind.Match });
        _start = Build(tree, end);
    }

    private int Add(Step s)
    {
        _steps.Add(s);
        return _steps.Count - 1;
    }

    /// <summary>The first step of <paramref name="re"/> followed by <paramref name="next"/> (built from the end, so that every step knows where it goes on).</summary>
    private int Build(Regexp re, int next)
    {
        switch (re.Op)
        {
            case Op.NoMatch: return Add(new Step { Kind = Kind.Rune, Ranges = [], Next = next });
            case Op.EmptyMatch: return next;
            case Op.Literal:
                for (var i = re.Rune.Count - 1; i >= 0; i--)
                {
                    var r = re.Rune[i];
                    var letters = new List<int> { r, r };
                    if ((re.Flags & ParseFlags.FoldCase) != 0)
                        for (var f = GoUnicode.SimpleFold(r); f != r; f = GoUnicode.SimpleFold(f)) letters.AddRange([f, f]);
                    next = Add(new Step { Kind = Kind.Rune, Ranges = [.. letters], Next = next });
                }
                return next;
            case Op.CharClass: return Add(new Step { Kind = Kind.Rune, Ranges = [.. re.Rune], Next = next });
            case Op.AnyCharNotNL: return Add(new Step { Kind = Kind.Rune, Ranges = [0, '\n' - 1, '\n' + 1, GoUnicode.MaxRune], Next = next });
            case Op.AnyChar: return Add(new Step { Kind = Kind.Rune, Ranges = [0, GoUnicode.MaxRune], Next = next });
            case Op.BeginLine or Op.EndLine or Op.BeginText or Op.EndText or Op.WordBoundary or Op.NoWordBoundary:
                return Add(new Step { Kind = Kind.Look, Look = re.Op, Next = next });
            case Op.Capture: return Build(re.Sub[0], next);
            case Op.Star: return Loop(re.Sub[0], next, atLeastOnce: false);
            case Op.Plus: return Loop(re.Sub[0], next, atLeastOnce: true);
            case Op.Quest: return Add(new Step { Kind = Kind.Split, Next = Build(re.Sub[0], next), Other = next });
            case Op.Repeat:
                if (re.Max == -1)
                {
                    next = re.Min == 0 ? Loop(re.Sub[0], next, atLeastOnce: false) : Loop(re.Sub[0], next, atLeastOnce: true);
                    for (var i = 1; i < re.Min; i++) next = Build(re.Sub[0], next);
                    return next;
                }
                var after = next;
                for (var i = re.Min; i < re.Max; i++) next = Add(new Step { Kind = Kind.Split, Next = Build(re.Sub[0], next), Other = after });
                for (var i = 0; i < re.Min; i++) next = Build(re.Sub[0], next);
                return next;
            case Op.Concat:
                for (var i = re.Sub.Count - 1; i >= 0; i--) next = Build(re.Sub[i], next);
                return next;
            case Op.Alternate:
                var way = Build(re.Sub[^1], next);
                for (var i = re.Sub.Count - 2; i >= 0; i--) way = Add(new Step { Kind = Kind.Split, Next = Build(re.Sub[i], next), Other = way });
                return way;
            default: throw new InvalidOperationException("unexpected regexp op " + re.Op);
        }
    }

    private int Loop(Regexp sub, int next, bool atLeastOnce)
    {
        var again = Add(new Step { Kind = Kind.Split, Other = next });
        var body = Build(sub, again);
        _steps[again] = _steps[again] with { Next = body };
        return atLeastOnce ? body : again;
    }

    public bool IsMatch(string text)
    {
        var steps = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_steps);
        // the character steps that wait for the next character, and the place each step was last reached at
        var (now, then, seen, stack) = (new List<int>(), new List<int>(), new int[steps.Length], new Stack<int>());
        var (before, at) = (-1, 0);
        for (var place = 1; ; place++)
        {
            var next = -1;
            var length = 0;
            if (at < text.Length)
            {
                next = text[at];
                length = 1;
                if (char.IsHighSurrogate(text[at]) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1])) (next, length) = (char.ConvertToUtf32(text[at], text[at + 1]), 2);
                else if (char.IsSurrogate(text[at])) next = 0xFFFD;
            }
            // `now` holds steps reached from the character before; a match may also start here
            stack.Push(_start);
            for (var i = now.Count - 1; i >= 0; i--) stack.Push(now[i]);
            now.Clear();
            while (stack.TryPop(out var i))
            {
                if (seen[i] == place) continue;
                seen[i] = place;
                ref readonly var s = ref steps[i];
                switch (s.Kind)
                {
                    case Kind.Match: return true;
                    case Kind.Split:
                        stack.Push(s.Other);
                        stack.Push(s.Next);
                        break;
                    case Kind.Look:
                        if (Holds(s.Look, before, next)) stack.Push(s.Next);
                        break;
                    default:
                        if (next >= 0 && Has(s.Ranges, next)) then.Add(s.Next);
                        break;
                }
            }
            if (next < 0) return false;
            (now, then) = (then, now);
            before = next;
            at += length;
        }
    }

    private static bool Holds(Op look, int before, int next) => look switch
    {
        Op.BeginText => before < 0,
        Op.EndText => next < 0,
        Op.BeginLine => before is < 0 or '\n',
        Op.EndLine => next is < 0 or '\n',
        Op.WordBoundary => IsWord(before) != IsWord(next),
        _ => IsWord(before) == IsWord(next),
    };

    private static bool IsWord(int r) => r is >= '0' and <= '9' or >= 'A' and <= 'Z' or '_' or >= 'a' and <= 'z';

    private static bool Has(int[] ranges, int r)
    {
        for (var i = 0; i < ranges.Length; i += 2)
            if (r >= ranges[i] && r <= ranges[i + 1]) return true;
        return false;
    }

    /// <summary>
    /// Whether .NET's NonBacktracking engine can't take this pattern: it looks for \b or \B, or repeats something that can
    /// be empty, which .NET (11.0) gets wrong for some of them: (?:b+|){2} doesn't match an empty text there.
    /// </summary>
    public static bool Needed(Regexp re) => re.Op switch
    {
        Op.WordBoundary or Op.NoWordBoundary => true,
        Op.Star or Op.Plus or Op.Quest or Op.Repeat => CanBeEmpty(re.Sub[0]) || Needed(re.Sub[0]),
        _ => re.Sub.Exists(Needed),
    };

    private static bool CanBeEmpty(Regexp re) => re.Op switch
    {
        Op.NoMatch or Op.CharClass or Op.AnyChar or Op.AnyCharNotNL => false,
        Op.Literal => re.Rune.Count == 0,
        Op.Capture or Op.Plus => CanBeEmpty(re.Sub[0]),
        Op.Repeat => re.Min == 0 || CanBeEmpty(re.Sub[0]),
        Op.Concat => re.Sub.TrueForAll(CanBeEmpty),
        Op.Alternate => re.Sub.Exists(CanBeEmpty),
        _ => true, // *, ?, an empty expression, and what looks at a place only
    };
}
