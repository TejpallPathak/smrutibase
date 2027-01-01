using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;
using SmrutiBase.GoRegexp;

namespace SmrutiBase;

/// <summary>
/// PocketBase's <c>tools/inflector</c>: names and sentences made from a text. Upper and lower case are Go's, one code point
/// for another (.NET leaves a few letters alone, such as the Turkish dotless i).
/// </summary>
internal static class Inflector
{
    /// <summary>The text with its first letter in upper case.</summary>
    public static string UcFirst(string s)
    {
        if (s.Length == 0) return s;
        Rune.DecodeFromUtf16(s, out var first, out var length);
        return string.Concat(new Rune(GoUnicode.ToUpper(first.Value)).ToString(), s.AsSpan(length));
    }

    /// <summary>The text as a sentence: capitalised, and with a period unless it ends with one, "?" or "!".</summary>
    public static string Sentenize(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return s;
        s = UcFirst(s);
        return s[^1] is '.' or '?' or '!' ? s : s + ".";
    }

    /// <summary>"myTestDB" as "my_test_db": split at every run of other characters than A-Z, a-z and 0-9, and in front of an
    /// upper-case letter that doesn't follow another one.</summary>
    public static string Snakecase(string s)
    {
        var result = new StringBuilder(s.Length + 8);
        var start = -1;
        for (var i = 0; i <= s.Length; i++)
        {
            if (i < s.Length && char.IsAsciiLetterOrDigit(s[i]))
            {
                if (start < 0) start = i;
                continue;
            }
            if (start < 0) continue;
            if (result.Length > 0) result.Append('_');
            for (var j = start; j < i; j++)
            {
                if (char.IsAsciiLetterUpper(s[j]) && j > start && !char.IsAsciiLetterUpper(s[j - 1])) result.Append('_');
                result.Append(char.ToLowerInvariant(s[j]));
            }
            start = -1;
        }
        return result.ToString();
    }

    /// <summary>"send_email" as "SendEmail": only letters and numbers, each run of them with its first one in upper case.</summary>
    public static string Camelize(string s)
    {
        var (letters, numbers) = (GoUnicode.Category("L")!, GoUnicode.Category("N")!);
        var result = new StringBuilder(s.Length);
        var upper = true;
        foreach (var c in s.EnumerateRunes())
        {
            if (!GoUnicode.In(letters, c.Value) && !GoUnicode.In(numbers, c.Value))
            {
                upper = true;
                continue;
            }
            result.Append((upper ? new Rune(GoUnicode.ToUpper(c.Value)) : c).ToString());
            upper = false;
        }
        return result.ToString();
    }

    /// <summary>
    /// "Hello, World!" as "hello-world": a-z and 0-9, letters of other alphabets as far as PocketBase's table knows them, and
    /// one <paramref name="delimiter"/> for whatever is between. Empty when nothing of the text is known.
    /// </summary>
    public static string Slugify(string s, string delimiter)
    {
        var result = new StringBuilder(s.Length);
        var between = false;
        foreach (var rune in s.EnumerateRunes())
        {
            var c = GoUnicode.ToLower(rune.Value);
            if (c < 0x80 && char.IsAsciiLetterOrDigit((char)c)) Add(((char)c).ToString());
            else if (c <= char.MaxValue && Latin.TryGetValue((char)c, out var known)) Add(known);
            else between = true;
        }
        return result.ToString();

        void Add(string text)
        {
            if (between && result.Length > 0) result.Append(delimiter);
            between = false;
            result.Append(text);
        }
    }

    /// <summary>"people" as "person": the first of PocketBase's rules that matches, or the word as it is.</summary>
    public static string Singularize(string word)
    {
        if (word.Length == 0) return word;
        for (var i = 0; i < SingularRules.Length; i++)
        {
            var rule = CompiledRules[i] ??= GoRegex.ForReplace(SingularRules[i].Pattern);
            if (rule.IsMatch(word)) return rule.Replace(word, SingularRules[i].Replacement);
        }
        return word;
    }

    private static readonly FrozenDictionary<char, string> Latin = new Dictionary<char, string>
    {
        // german
        ['ä'] = "ae", ['ö'] = "oe", ['ü'] = "ue", ['ß'] = "ss",
        // cyrillic
        ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "g", ['д'] = "d", ['е'] = "e", ['ж'] = "zh", ['з'] = "z", ['и'] = "i", ['й'] = "i", ['к'] = "k", ['л'] = "l",
        ['м'] = "m", ['н'] = "n", ['о'] = "o", ['п'] = "p", ['р'] = "r", ['с'] = "s", ['т'] = "t", ['у'] = "u", ['ф'] = "f", ['х'] = "h", ['ц'] = "c", ['ч'] = "ch",
        ['ш'] = "sh", ['щ'] = "sht", ['ъ'] = "y", ['ь'] = "x", ['ю'] = "u", ['я'] = "q", ['ђ'] = "dj", ['ё'] = "yo", ['є'] = "ye", ['і'] = "i", ['ґ'] = "g", ['ї'] = "i",
        ['ј'] = "j", ['ћ'] = "c", ['ы'] = "y", ['э'] = "e",
        // spanish/french
        ['á'] = "a", ['à'] = "a", ['â'] = "a", ['é'] = "e", ['è'] = "e", ['ë'] = "e", ['ê'] = "e", ['æ'] = "ae", ['ç'] = "c", ['î'] = "i", ['í'] = "i", ['ï'] = "i",
        ['ô'] = "o", ['ó'] = "o", ['œ'] = "oe", ['ù'] = "u", ['ú'] = "u", ['û'] = "u", ['ÿ'] = "y", ['ñ'] = "n",
        // greek
        ['α'] = "a", ['ά'] = "a", ['β'] = "v", ['γ'] = "g", ['δ'] = "d", ['ε'] = "e", ['έ'] = "e", ['ζ'] = "z", ['η'] = "i", ['θ'] = "th", ['ι'] = "i", ['ί'] = "i",
        ['κ'] = "k", ['λ'] = "l", ['μ'] = "m", ['ν'] = "n", ['ξ'] = "x", ['ο'] = "o", ['ό'] = "o", ['π'] = "p", ['ρ'] = "r", ['σ'] = "s", ['ς'] = "s", ['τ'] = "t",
        ['υ'] = "u", ['ύ'] = "u", ['φ'] = "f", ['χ'] = "ch", ['ψ'] = "ps", ['ω'] = "o",
    }.ToFrozenDictionary();

    private static readonly (string Pattern, string Replacement)[] SingularRules =
    [
        (@"(?i)([nrlm]ese|deer|fish|sheep|measles|ois|pox|media|ss)$", "${1}"),
        (@"(?i)^(sea[- ]bass)$", "${1}"),
        (@"(?i)(s)tatuses$", "${1}tatus"),
        (@"(?i)(f)eet$", "${1}oot"),
        (@"(?i)(t)eeth$", "${1}ooth"),
        (@"(?i)^(.*)(menu)s$", "${1}${2}"),
        (@"(?i)(quiz)zes$", "${1}"),
        (@"(?i)(matr)ices$", "${1}ix"),
        (@"(?i)(vert|ind)ices$", "${1}ex"),
        (@"(?i)^(ox)en", "${1}"),
        (@"(?i)(alias)es$", "${1}"),
        (@"(?i)(alumn|bacill|cact|foc|fung|nucle|radi|stimul|syllab|termin|viri?)i$", "${1}us"),
        (@"(?i)([ftw]ax)es", "${1}"),
        (@"(?i)(cris|ax|test)es$", "${1}is"),
        (@"(?i)(shoe)s$", "${1}"),
        (@"(?i)(o)es$", "${1}"),
        (@"(?i)ouses$", "ouse"),
        (@"(?i)([^a])uses$", "${1}us"),
        (@"(?i)([m|l])ice$", "${1}ouse"),
        (@"(?i)(x|ch|ss|sh)es$", "${1}"),
        (@"(?i)(m)ovies$", "${1}ovie"),
        (@"(?i)(s)eries$", "${1}eries"),
        (@"(?i)([^aeiouy]|qu)ies$", "${1}y"),
        (@"(?i)([lr])ves$", "${1}f"),
        (@"(?i)(tive)s$", "${1}"),
        (@"(?i)(hive)s$", "${1}"),
        (@"(?i)(drive)s$", "${1}"),
        (@"(?i)([^fo])ves$", "${1}fe"),
        (@"(?i)(^analy)ses$", "${1}sis"),
        (@"(?i)(analy|diagno|^ba|(p)arenthe|(p)rogno|(s)ynop|(t)he)ses$", "${1}${2}sis"),
        (@"(?i)([ti])a$", "${1}um"),
        (@"(?i)(p)eople$", "${1}erson"),
        (@"(?i)(m)en$", "${1}an"),
        (@"(?i)(c)hildren$", "${1}hild"),
        (@"(?i)(n)ews$", "${1}ews"),
        (@"(?i)(n)etherlands$", "${1}etherlands"),
        (@"(?i)eaus$", "eau"),
        (@"(?i)(currenc)ies$", "${1}y"),
        (@"(?i)^(.*us)$", "${1}"),
        (@"(?i)s$", ""),
    ];

    private static readonly Regex?[] CompiledRules = new Regex?[SingularRules.Length]; // each made when it is first asked for
}
