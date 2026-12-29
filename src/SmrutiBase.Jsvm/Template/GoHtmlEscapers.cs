using System.Globalization;
using System.Text;
using SmrutiBase.Jsvm.QuickJs;

namespace SmrutiBase.Jsvm.Template;

/// <summary>html/template's content types (content.go), and Plain/Unsafe for attribute types (attr.go).</summary>
internal enum ContentType : byte { Plain, Css, Html, HtmlAttr, JS, JSStr, Url, Srcset, Unsafe }

/// <summary>
/// html/template's escaping functions (html.go, js.go, css.go, url.go, content.go, attr.go), each as the
/// <c>func(...interface {}) string</c> the escaper adds to a pipeline. Text is worked on as Go's bytes where Go's code
/// looks at bytes (URLs, srcsets, CSS decoding, tags), and as runes elsewhere.
/// </summary>
internal static class GoHtmlEscapers
{
    public const string FilterFailsafe = "ZgotmplZ";

    static readonly GoTType EscaperType = GoTType.Func([GoTType.SliceAny], [GoTType.String], variadic: true);

    /// <summary>escape.go's funcMap: the escapers by the names the escaper writes into pipelines.</summary>
    public static readonly KeyValuePair<string, GoValue>[] FuncMap =
    [
        F("_html_template_attrescaper", AttrEscaper),
        F("_html_template_commentescaper", _ => ""),
        F("_html_template_cssescaper", CssEscaper),
        F("_html_template_cssvaluefilter", CssValueFilter),
        F("_html_template_htmlnamefilter", HtmlNameFilter),
        F("_html_template_htmlescaper", HtmlEscaper),
        F("_html_template_jsregexpescaper", JsRegexpEscaper),
        F("_html_template_jsstrescaper", JsStrEscaper),
        F("_html_template_jstmpllitescaper", JsTmplLitEscaper),
        F("_html_template_jsvalescaper", JsValEscaper),
        F("_html_template_nospaceescaper", HtmlNospaceEscaper),
        F("_html_template_rcdataescaper", RcdataEscaper),
        F("_html_template_srcsetescaper", SrcsetFilterAndEscaper),
        F("_html_template_urlescaper", a => UrlProcessor(false, a)),
        F("_html_template_urlfilter", UrlFilter),
        F("_html_template_urlnormalizer", a => UrlProcessor(true, a)),
        F("_eval_args_", EvalArgs),
    ];

    static KeyValuePair<string, GoValue> F(string name, Func<GoValue[], string> f) =>
        new(name, GoValue.Of(EscaperType, new GoFunc(EscaperType, args => GoValue.FromString(f(args)))));

    static IGoHostResolver? Hosts => TemplateBuiltins.CurrentHosts;

    // ---- content.go ---------------------------------------------------------------------------------------------------

    // an argument as the any a Go func receives: a nil interface is Invalid (nil)
    static GoValue Unwrap(GoValue v)
    {
        while (v.HasElem)
        {
            if (v.IsNil) return v.Kind == GoKind.Pointer ? v : GoValue.Invalid;
            v = v.Elem();
        }
        return v;
    }

    static ContentType TypeOf(GoTType t) =>
        t == GoTType.Css ? ContentType.Css
        : t == GoTType.Html ? ContentType.Html
        : t == GoTType.HtmlAttr ? ContentType.HtmlAttr
        : t == GoTType.JS ? ContentType.JS
        : t == GoTType.JSStr ? ContentType.JSStr
        : t == GoTType.Url ? ContentType.Url
        : t == GoTType.Srcset ? ContentType.Srcset
        : ContentType.Unsafe;

    /// <summary>stringify: one string or content value as it is, else fmt.Sprint of the non-nil arguments.</summary>
    public static (string S, ContentType T) Stringify(GoValue[] args)
    {
        if (args.Length == 1)
        {
            var a = Unwrap(args[0]);
            if (a.IsValid && a.Kind == GoKind.String)
            {
                if (a.Type == GoTType.String) return (a.Str, ContentType.Plain);
                if (TypeOf(a.Type!) is var t and not ContentType.Unsafe) return (a.Str, t);
            }
        }
        var list = new List<GoValue>(args.Length);
        foreach (var arg in args)
        {
            var u = Unwrap(arg);
            if (u.IsValid) list.Add(u);
        }
        return (GoFmt.Sprint([.. list], Hosts), ContentType.Plain);
    }

    // escape.go's evalArgs: one string as it is, else fmt.Sprint of all of them (nil prints <nil>)
    static string EvalArgs(GoValue[] args)
    {
        if (args.Length == 1 && Unwrap(args[0]) is { IsValid: true } a && a.Type == GoTType.String) return a.Str;
        var list = new GoValue[args.Length];
        for (var i = 0; i < args.Length; i++) list[i] = Unwrap(args[i]);
        return GoFmt.Sprint(list, Hosts);
    }

    // ---- attr.go ------------------------------------------------------------------------------------------------------

    static readonly Dictionary<string, ContentType> AttrTypeMap = new(StringComparer.Ordinal)
    {
        ["accept"] = ContentType.Plain, ["accept-charset"] = ContentType.Unsafe, ["action"] = ContentType.Url,
        ["alt"] = ContentType.Plain, ["archive"] = ContentType.Url, ["async"] = ContentType.Unsafe,
        ["autocomplete"] = ContentType.Plain, ["autofocus"] = ContentType.Plain, ["autoplay"] = ContentType.Plain,
        ["background"] = ContentType.Url, ["border"] = ContentType.Plain, ["checked"] = ContentType.Plain,
        ["cite"] = ContentType.Url, ["challenge"] = ContentType.Unsafe, ["charset"] = ContentType.Unsafe,
        ["class"] = ContentType.Plain, ["classid"] = ContentType.Url, ["codebase"] = ContentType.Url,
        ["cols"] = ContentType.Plain, ["colspan"] = ContentType.Plain, ["content"] = ContentType.Unsafe,
        ["contenteditable"] = ContentType.Plain, ["contextmenu"] = ContentType.Plain, ["controls"] = ContentType.Plain,
        ["coords"] = ContentType.Plain, ["crossorigin"] = ContentType.Unsafe, ["data"] = ContentType.Url,
        ["datetime"] = ContentType.Plain, ["default"] = ContentType.Plain, ["defer"] = ContentType.Unsafe,
        ["dir"] = ContentType.Plain, ["dirname"] = ContentType.Plain, ["disabled"] = ContentType.Plain,
        ["draggable"] = ContentType.Plain, ["dropzone"] = ContentType.Plain, ["enctype"] = ContentType.Unsafe,
        ["for"] = ContentType.Plain, ["form"] = ContentType.Unsafe, ["formaction"] = ContentType.Url,
        ["formenctype"] = ContentType.Unsafe, ["formmethod"] = ContentType.Unsafe,
        ["formnovalidate"] = ContentType.Unsafe, ["formtarget"] = ContentType.Plain, ["headers"] = ContentType.Plain,
        ["height"] = ContentType.Plain, ["hidden"] = ContentType.Plain, ["high"] = ContentType.Plain,
        ["href"] = ContentType.Url, ["hreflang"] = ContentType.Plain, ["http-equiv"] = ContentType.Unsafe,
        ["icon"] = ContentType.Url, ["id"] = ContentType.Plain, ["ismap"] = ContentType.Plain,
        ["keytype"] = ContentType.Unsafe, ["kind"] = ContentType.Plain, ["label"] = ContentType.Plain,
        ["lang"] = ContentType.Plain, ["language"] = ContentType.Unsafe, ["list"] = ContentType.Plain,
        ["longdesc"] = ContentType.Url, ["loop"] = ContentType.Plain, ["low"] = ContentType.Plain,
        ["manifest"] = ContentType.Url, ["max"] = ContentType.Plain, ["maxlength"] = ContentType.Plain,
        ["media"] = ContentType.Plain, ["mediagroup"] = ContentType.Plain, ["method"] = ContentType.Unsafe,
        ["min"] = ContentType.Plain, ["multiple"] = ContentType.Plain, ["name"] = ContentType.Plain,
        ["novalidate"] = ContentType.Unsafe, ["open"] = ContentType.Plain, ["optimum"] = ContentType.Plain,
        ["pattern"] = ContentType.Unsafe, ["placeholder"] = ContentType.Plain, ["poster"] = ContentType.Url,
        ["profile"] = ContentType.Url, ["preload"] = ContentType.Plain, ["pubdate"] = ContentType.Plain,
        ["radiogroup"] = ContentType.Plain, ["readonly"] = ContentType.Plain, ["rel"] = ContentType.Unsafe,
        ["required"] = ContentType.Plain, ["reversed"] = ContentType.Plain, ["rows"] = ContentType.Plain,
        ["rowspan"] = ContentType.Plain, ["sandbox"] = ContentType.Unsafe, ["spellcheck"] = ContentType.Plain,
        ["scope"] = ContentType.Plain, ["scoped"] = ContentType.Plain, ["seamless"] = ContentType.Plain,
        ["selected"] = ContentType.Plain, ["shape"] = ContentType.Plain, ["size"] = ContentType.Plain,
        ["sizes"] = ContentType.Plain, ["span"] = ContentType.Plain, ["src"] = ContentType.Url,
        ["srcdoc"] = ContentType.Html, ["srclang"] = ContentType.Plain, ["srcset"] = ContentType.Srcset,
        ["start"] = ContentType.Plain, ["step"] = ContentType.Plain, ["style"] = ContentType.Css,
        ["tabindex"] = ContentType.Plain, ["target"] = ContentType.Plain, ["title"] = ContentType.Plain,
        ["type"] = ContentType.Unsafe, ["usemap"] = ContentType.Url, ["value"] = ContentType.Unsafe,
        ["width"] = ContentType.Plain, ["wrap"] = ContentType.Plain, ["xmlns"] = ContentType.Url,
    };

    /// <summary>attrType: the content type of an attribute's value, by its (lower-case) name.</summary>
    public static ContentType AttrType(string name)
    {
        if (name.StartsWith("data-", StringComparison.Ordinal)) name = name[5..];
        else if (name.IndexOf(':') is var colon and >= 0)
        {
            if (name[..colon] == "xmlns") return ContentType.Url;
            name = name[(colon + 1)..];
        }
        if (AttrTypeMap.TryGetValue(name, out var t)) return t;
        if (name.StartsWith("on", StringComparison.Ordinal)) return ContentType.JS;
        if (name.Contains("src", StringComparison.Ordinal) || name.Contains("uri", StringComparison.Ordinal) || name.Contains("url", StringComparison.Ordinal))
            return ContentType.Url;
        return ContentType.Plain;
    }

    // ---- html.go ------------------------------------------------------------------------------------------------------

    static string[] Table(params (int Index, string Repl)[] entries)
    {
        var t = new string[entries.Max(e => e.Index) + 1];
        Array.Fill(t, "");
        foreach (var (i, r) in entries) t[i] = r;
        return t;
    }

    static readonly string[] HtmlReplacementTable = Table((0, "\uFFFD"), ('"', "&#34;"), ('&', "&amp;"), ('\'', "&#39;"), ('+', "&#43;"), ('<', "&lt;"), ('>', "&gt;"));
    static readonly string[] HtmlNormReplacementTable = Table((0, "\uFFFD"), ('"', "&#34;"), ('\'', "&#39;"), ('+', "&#43;"), ('<', "&lt;"), ('>', "&gt;"));
    static readonly string[] HtmlNospaceReplacementTable = Table((0, "&#xfffd;"), ('\t', "&#9;"), ('\n', "&#10;"), ('\v', "&#11;"),
        ('\f', "&#12;"), ('\r', "&#13;"), (' ', "&#32;"), ('"', "&#34;"), ('&', "&amp;"), ('\'', "&#39;"), ('+', "&#43;"),
        ('<', "&lt;"), ('=', "&#61;"), ('>', "&gt;"), ('`', "&#96;"));
    static readonly string[] HtmlNospaceNormReplacementTable = Table((0, "&#xfffd;"), ('\t', "&#9;"), ('\n', "&#10;"), ('\v', "&#11;"),
        ('\f', "&#12;"), ('\r', "&#13;"), (' ', "&#32;"), ('"', "&#34;"), ('\'', "&#39;"), ('+', "&#43;"),
        ('<', "&lt;"), ('=', "&#61;"), ('>', "&gt;"), ('`', "&#96;"));

    static string HtmlNospaceEscaper(GoValue[] args)
    {
        var (s, t) = Stringify(args);
        if (s.Length == 0) return FilterFailsafe;
        if (t == ContentType.Html) return HtmlReplacer(StripTags(s), HtmlNospaceNormReplacementTable, false);
        return HtmlReplacer(s, HtmlNospaceReplacementTable, false);
    }

    static string AttrEscaper(GoValue[] args)
    {
        var (s, t) = Stringify(args);
        if (t == ContentType.Html) return HtmlReplacer(StripTags(s), HtmlNormReplacementTable, true);
        return HtmlReplacer(s, HtmlReplacementTable, true);
    }

    static string RcdataEscaper(GoValue[] args)
    {
        var (s, t) = Stringify(args);
        if (t == ContentType.Html) return HtmlReplacer(s, HtmlNormReplacementTable, true);
        return HtmlReplacer(s, HtmlReplacementTable, true);
    }

    static string HtmlEscaper(GoValue[] args)
    {
        var (s, t) = Stringify(args);
        if (t == ContentType.Html) return s;
        return HtmlReplacer(s, HtmlReplacementTable, true);
    }

    static string HtmlReplacer(string s, string[] table, bool badRunes)
    {
        StringBuilder? b = null;
        var written = 0;
        for (var i = 0; i < s.Length;)
        {
            var r = GoQuote.RuneAt(s, i, out var w);
            if (r < table.Length)
            {
                if (table[r].Length != 0)
                {
                    b ??= new StringBuilder(s.Length + 16);
                    b.Append(s, written, i - written).Append(table[r]);
                    written = i + w;
                }
            }
            else if (badRunes) { }
            else if (r is >= 0xfdd0 and <= 0xfdef || r is >= 0xfff0 and <= 0xffff)
            {
                b ??= new StringBuilder(s.Length + 16);
                b.Append(s, written, i - written).Append("&#x").Append(r.ToString("x", CultureInfo.InvariantCulture)).Append(';');
                written = i + w;
            }
            i += w;
        }
        if (b is null) return s;
        return b.Append(s, written, s.Length - written).ToString();
    }

    /// <summary>stripTags: the text content of an HTML fragment, tags and comments dropped.</summary>
    internal static string StripTags(string html)
    {
        var s = Encoding.UTF8.GetBytes(html);
        var b = new List<byte>(s.Length);
        var c = new HtmlContext();
        var i = 0;
        var allText = true;
        while (i != s.Length)
        {
            if (c.Delim == HtmlDelim.delimNone)
            {
                var st = c.State;
                if (c.Element != HtmlElement.elementNone && !HtmlContext.IsInTag(st)) st = HtmlState.stateRCDATA;
                var (d, nread) = HtmlTransitions.Transition(st, c, s.AsSpan(i));
                var i1 = i + nread;
                if (c.State is HtmlState.stateText or HtmlState.stateRCDATA)
                {
                    var j = i1;
                    if (d.State != c.State)
                    {
                        for (var j1 = j - 1; j1 >= i; j1--)
                        {
                            if (s[j1] == '<')
                            {
                                j = j1;
                                break;
                            }
                        }
                    }
                    b.AddRange(s.AsSpan(i, j - i));
                }
                else allText = false;
                c = d;
                i = i1;
                continue;
            }
            var idx = s.AsSpan(i).IndexOfAny(HtmlTransitions.DelimEnds(c.Delim));
            if (idx < 0) break;
            var e = i + idx;
            if (c.Delim != HtmlDelim.delimSpaceOrTagEnd) e++;
            c = new HtmlContext { State = HtmlState.stateTag, Element = c.Element };
            i = e;
        }
        if (allText) return html;
        if (c.State is HtmlState.stateText or HtmlState.stateRCDATA) b.AddRange(s.AsSpan(i));
        return GoUtf8.Decode(b.ToArray());
    }

    static string HtmlNameFilter(GoValue[] args)
    {
        var (s, t) = Stringify(args);
        if (t == ContentType.HtmlAttr) return s;
        if (s.Length == 0) return FilterFailsafe;
        s = s.ToLowerInvariant().Replace('\u0130', 'i'); // .NET leaves the I with a dot as it is
        if (AttrType(s) != ContentType.Plain) return FilterFailsafe;
        foreach (var ch in s)
            if (ch is not (>= '0' and <= '9' or >= 'a' and <= 'z')) return FilterFailsafe;
        return s;
    }

    // ---- js.go --------------------------------------------------------------------------------------------------------

    const string JsWhitespace = "\f\n\r\t\v\u0020\u00a0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000\ufeff";
    static readonly int[] JsWhitespaceRunes = [.. JsWhitespace.Select(ch => (int)ch)];

    // bytes.TrimRight(s, jsWhitespace): trailing runes in the set dropped (a bad byte is U+FFFD, not in the set)
    static ReadOnlySpan<byte> TrimRightJsWhitespace(ReadOnlySpan<byte> s)
    {
        while (s.Length > 0)
        {
            var (r, size) = DecodeLastRune(s);
            if (Array.IndexOf(JsWhitespaceRunes, r) < 0) break;
            s = s[..^size];
        }
        return s;
    }

    static (int Rune, int Size) DecodeLastRune(ReadOnlySpan<byte> s)
    {
        if (s[^1] < 0x80) return (s[^1], 1);
        var start = s.Length - 1;
        var lim = Math.Max(0, s.Length - 4);
        for (start--; start >= lim; start--)
            if ((s[start] & 0xC0) != 0x80) break;
        if (start < 0) start = 0;
        var (r, size) = GoUtf8.DecodeRune(s[start..]);
        if (start + size != s.Length) return (0xFFFD, 1);
        return (r, size);
    }

    static readonly HashSet<string> RegexpPrecederKeywords = new(StringComparer.Ordinal)
    {
        "break", "case", "continue", "delete", "do", "else", "finally", "in", "instanceof", "return", "throw", "try",
        "typeof", "void", "yield",
    };

    /// <summary>nextJSCtx: whether a '/' after this JS text starts a regexp or is a division.</summary>
    internal static HtmlJsCtx NextJSCtx(ReadOnlySpan<byte> s, HtmlJsCtx preceding)
    {
        s = TrimRightJsWhitespace(s);
        if (s.Length == 0) return preceding;
        var n = s.Length;
        var c = s[n - 1];
        switch (c)
        {
            case (byte)'+' or (byte)'-':
            {
                var start = n - 1;
                while (start > 0 && s[start - 1] == c) start--;
                return ((n - start) & 1) == 1 ? HtmlJsCtx.jsCtxRegexp : HtmlJsCtx.jsCtxDivOp;
            }
            case (byte)'.':
                return n != 1 && s[n - 2] is >= (byte)'0' and <= (byte)'9' ? HtmlJsCtx.jsCtxDivOp : HtmlJsCtx.jsCtxRegexp;
            case (byte)',' or (byte)'<' or (byte)'>' or (byte)'=' or (byte)'*' or (byte)'%' or (byte)'&' or (byte)'|' or (byte)'^' or (byte)'?'
                or (byte)'!' or (byte)'~' or (byte)'(' or (byte)'[' or (byte)':' or (byte)';' or (byte)'{' or (byte)'}':
                return HtmlJsCtx.jsCtxRegexp;
            default:
            {
                var j = n;
                while (j > 0 && IsJSIdentPart(s[j - 1])) j--;
                if (RegexpPrecederKeywords.Contains(Encoding.Latin1.GetString(s[j..])) && !TrimRightJsWhitespace(s[..j]).EndsWith("."u8))
                    return HtmlJsCtx.jsCtxRegexp;
                return HtmlJsCtx.jsCtxDivOp;
            }
        }
    }

    internal static bool IsJSIdentPart(int r) => r == '$' || r is >= '0' and <= '9' || r is >= 'A' and <= 'Z' || r == '_' || r is >= 'a' and <= 'z';

    internal static bool IsJSType(string mimeType)
    {
        var semi = mimeType.IndexOf(';');
        if (semi >= 0) mimeType = mimeType[..semi];
        mimeType = GoTrimSpace(mimeType.ToLowerInvariant());
        return mimeType is "" or "application/ecmascript" or "application/javascript" or "application/json" or "application/ld+json"
            or "application/x-ecmascript" or "application/x-javascript" or "module" or "text/ecmascript" or "text/javascript"
            or "text/javascript1.0" or "text/javascript1.1" or "text/javascript1.2" or "text/javascript1.3" or "text/javascript1.4"
            or "text/javascript1.5" or "text/jscript" or "text/livescript" or "text/x-ecmascript" or "text/x-javascript";
    }

    // strings.TrimSpace: Unicode white space at both ends
    static string GoTrimSpace(string s)
    {
        int a = 0, b = s.Length;
        while (a < b && GoQuote.IsGoSpace(GoQuote.RuneAt(s, a, out var w))) a += w;
        while (b > a)
        {
            var w = char.IsLowSurrogate(s[b - 1]) && b - 2 >= a && char.IsHighSurrogate(s[b - 2]) ? 2 : 1;
            if (!GoQuote.IsGoSpace(GoQuote.RuneAt(s, b - w, out _))) break;
            b -= w;
        }
        return s[a..b];
    }

    static string? JsonTypeName(object o) => o switch
    {
        JsFunctionMarker => "func(goja.FunctionCall) goja.Value",
        HostFunction f => Binds.GoFuncs.TypeOf(f).Name,
        GoFunc f => f.Type.Name,
        System.Numerics.Complex => "complex128",
        _ => null,
    };

    // time.Time's MarshalJSON for the json writer
    sealed class TimeJson(GoTime t) : SmrutiBase.IGoJsonMarshaler
    {
        public string? MarshalGoJson()
        {
            try
            {
                return "\"" + t.StrictRfc3339() + "\"";
            }
            catch (SmrutiBase.GoHttp.GoNetError e)
            {
                throw new TemplateJsonError("json: error calling MarshalJSON for type time.Time: Time.MarshalJSON: " + e.Message);
            }
        }
    }

    sealed class TemplateJsonError(string message) : Exception(message);

    /// <summary>A template value as the plain value Go's json writer takes (what goja exported, or a host object).</summary>
    internal static object? ToRaw(GoValue v)
    {
        v = Unwrap(v);
        if (!v.IsValid) return null;
        return v.Kind switch
        {
            GoKind.String => v.Str,
            GoKind.Bool => v.Bool,
            GoKind.Float32 or GoKind.Float64 => v.Float,
            GoKind.Complex64 or GoKind.Complex128 => v.Complex,
            _ when v.Type!.IsInt => v.Int,
            _ when v.Type!.IsUint => (long)v.Uint,
            _ when v.Type == GoTType.JsonRaw => new GoJsonRaw(v.Type.StringOf!(v)),
            _ when v.Type == GoTType.JsonMap && v.Data is null => new Dictionary<string, object?>(),
            _ when v.Type == GoTType.JsonArray && v.Data is null => new List<object?>(),
            GoKind.Map when v.Data is ExportedMap m => m.Raw,
            GoKind.Slice when v.Data is ExportedSlice l => l.Raw,
            GoKind.Slice when v.Data is byte[] bytes => bytes,
            GoKind.Struct when v.Data is GoTime t => new TimeJson(t),
            GoKind.Func => v.Data is GoFunc { Call: not null } f ? f : JsFunctionMarker.Instance,
            _ => v.Data,
        };
    }

    static string JsValEscaper(GoValue[] args)
    {
        object? raw;
        if (args.Length == 1)
        {
            var a = Unwrap(args[0]);
            if (a.IsValid && a.Type == GoTType.JS) return a.Str;
            if (a.IsValid && a.Type == GoTType.JSStr) return "\"" + a.Str + "\"";
            // a fmt.Stringer that isn't a json.Marshaler is written as its String() (time.Month, time.Duration, ...)
            raw = a.IsValid && a.Data is GeoPoint point ? point.ToString()
                : a.IsValid && a.Type is { StringOf: { } stringOf, IsJson: false } ? stringOf(a) : ToRaw(a);
        }
        else
        {
            var list = new GoValue[args.Length];
            for (var i = 0; i < args.Length; i++) list[i] = Unwrap(args[i]);
            raw = GoFmt.Sprint(list, Hosts);
        }
        string? json;
        string? error;
        try
        {
            json = SmrutiBase.GoJsonWriter.MarshalV1(raw, JsonTypeName, out error);
        }
        catch (TemplateJsonError e)
        {
            (json, error) = (null, e.Message);
        }
        if (json is null)
        {
            var errStr = ScriptTagRe(error ?? "");
            errStr = errStr.Replace("*/", "* /", StringComparison.Ordinal).Replace("<!--", "\\x3C!--", StringComparison.Ordinal);
            return " /* " + errStr + " */null ";
        }
        if (json.Length == 0) return " null ";
        var first = GoQuote.RuneAt(json, 0, out _);
        var last = json[^1];
        if (IsJSIdentPart(first) || IsJSIdentPart(last)) return " " + json + " ";
        return json;
    }

    // scriptTagRe.ReplaceAll(err, `\x3C${1}script`) for (?i)<(/?)script
    static string ScriptTagRe(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length;)
        {
            if (s[i] == '<')
            {
                var j = i + 1;
                var slash = j < s.Length && s[j] == '/';
                if (slash) j++;
                if (j + 6 <= s.Length && MatchesScriptFold(s.AsSpan(j, 6)))
                {
                    sb.Append("\\x3C").Append(slash ? "/" : "").Append("script");
                    i = j + 6;
                    continue;
                }
            }
            sb.Append(s[i]);
            i++;
        }
        return sb.ToString();
    }

    // "script" under Go's (?i) folding (ſ folds with s, K with k: only s and t, r, i, p, c here; ſ is U+017F)
    static bool MatchesScriptFold(ReadOnlySpan<char> w)
    {
        const string word = "script";
        for (var k = 0; k < 6; k++)
        {
            var ch = char.ToLowerInvariant(w[k]);
            if (ch == word[k]) continue;
            if (word[k] == 's' && w[k] == '\u017F') continue;
            return false;
        }
        return true;
    }

    static string[] JsTable(params (int Index, string Repl)[] entries) => Table(entries);

    static readonly string[] LowUnicodeReplacementTable = BuildLowUnicode();

    static string[] BuildLowUnicode()
    {
        var t = new string[0x20];
        for (var i = 0; i < 0x20; i++) t[i] = "\\u" + i.ToString("x4", CultureInfo.InvariantCulture);
        t['\t'] = "\\t";
        t['\n'] = "\\n";
        t['\f'] = "\\f";
        t['\r'] = "\\r";
        return t;
    }

    static readonly string[] JsStrReplacementTable = JsTable((0, "\\u0000"), ('\t', "\\t"), ('\n', "\\n"), ('\v', "\\u000b"),
        ('\f', "\\f"), ('\r', "\\r"), ('"', "\\u0022"), ('`', "\\u0060"), ('&', "\\u0026"), ('\'', "\\u0027"), ('+', "\\u002b"),
        ('/', "\\/"), ('<', "\\u003c"), ('>', "\\u003e"), ('\\', "\\\\"));
    static readonly string[] JsBqStrReplacementTable = JsTable((0, "\\u0000"), ('\t', "\\t"), ('\n', "\\n"), ('\v', "\\u000b"),
        ('\f', "\\f"), ('\r', "\\r"), ('"', "\\u0022"), ('`', "\\u0060"), ('&', "\\u0026"), ('\'', "\\u0027"), ('+', "\\u002b"),
        ('/', "\\/"), ('<', "\\u003c"), ('>', "\\u003e"), ('\\', "\\\\"), ('$', "\\u0024"), ('{', "\\u007b"), ('}', "\\u007d"));
    static readonly string[] JsStrNormReplacementTable = JsTable((0, "\\u0000"), ('\t', "\\t"), ('\n', "\\n"), ('\v', "\\u000b"),
        ('\f', "\\f"), ('\r', "\\r"), ('"', "\\u0022"), ('&', "\\u0026"), ('\'', "\\u0027"), ('`', "\\u0060"), ('+', "\\u002b"),
        ('/', "\\/"), ('<', "\\u003c"), ('>', "\\u003e"));
    static readonly string[] JsRegexpReplacementTable = JsTable((0, "\\u0000"), ('\t', "\\t"), ('\n', "\\n"), ('\v', "\\u000b"),
        ('\f', "\\f"), ('\r', "\\r"), ('"', "\\u0022"), ('$', "\\$"), ('&', "\\u0026"), ('\'', "\\u0027"), ('(', "\\("),
        (')', "\\)"), ('*', "\\*"), ('+', "\\u002b"), ('-', "\\-"), ('.', "\\."), ('/', "\\/"), ('<', "\\u003c"), ('>', "\\u003e"),
        ('?', "\\?"), ('[', "\\["), ('\\', "\\\\"), (']', "\\]"), ('^', "\\^"), ('{', "\\{"), ('|', "\\|"), ('}', "\\}"));

    static string JsStrEscaper(GoValue[] args)
    {
        var (s, t) = Stringify(args);
        return Replace(s, t == ContentType.JSStr ? JsStrNormReplacementTable : JsStrReplacementTable);
    }

    static string JsTmplLitEscaper(GoValue[] args) => Replace(Stringify(args).S, JsBqStrReplacementTable);

    static string JsRegexpEscaper(GoValue[] args)
    {
        var s = Replace(Stringify(args).S, JsRegexpReplacementTable);
        return s.Length == 0 ? "(?:)" : s;
    }

    static string Replace(string s, string[] table)
    {
        StringBuilder? b = null;
        var written = 0;
        for (var i = 0; i < s.Length;)
        {
            var r = GoQuote.RuneAt(s, i, out var w);
            string repl;
            if (r < LowUnicodeReplacementTable.Length) repl = LowUnicodeReplacementTable[r];
            else if (r < table.Length && table[r].Length != 0) repl = table[r];
            else if (r == 0x2028) repl = "\\u2028";
            else if (r == 0x2029) repl = "\\u2029";
            else
            {
                i += w;
                continue;
            }
            b ??= new StringBuilder(s.Length + 16);
            b.Append(s, written, i - written).Append(repl);
            written = i + w;
            i += w;
        }
        if (b is null) return s;
        return b.Append(s, written, s.Length - written).ToString();
    }

    // ---- css.go -------------------------------------------------------------------------------------------------------

    internal static bool EndsWithCSSKeyword(ReadOnlySpan<byte> b, string kw)
    {
        var i = b.Length - kw.Length;
        if (i < 0) return false;
        if (i != 0)
        {
            var (r, _) = DecodeLastRune(b[..i]);
            if (IsCSSNmchar(r)) return false;
        }
        var tail = b[i..];
        for (var k = 0; k < kw.Length; k++)
        {
            var ch = tail[k];
            if (ch is >= (byte)'A' and <= (byte)'Z') ch = (byte)(ch + 32);
            if (ch != kw[k]) return false;
        }
        return true;
    }

    static bool IsCSSNmchar(int r) =>
        r is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_'
        || r is >= 0x80 and <= 0xd7ff || r is >= 0xe000 and <= 0xfffd || r is >= 0x10000 and <= 0x10ffff;

    /// <summary>decodeCSS: CSS escapes (\hex with an optional space, \char) decoded.</summary>
    internal static byte[] DecodeCSS(ReadOnlySpan<byte> s)
    {
        if (s.IndexOf((byte)'\\') < 0) return s.ToArray();
        var b = new List<byte>(s.Length);
        while (s.Length != 0)
        {
            var i = s.IndexOf((byte)'\\');
            if (i < 0) i = s.Length;
            b.AddRange(s[..i]);
            s = s[i..];
            if (s.Length < 2) break;
            if (IsHex(s[1]))
            {
                var j = 2;
                while (j < s.Length && j < 7 && IsHex(s[j])) j++;
                var r = HexDecode(s[1..j]);
                if (r > 0x10FFFF)
                {
                    r /= 16;
                    j--;
                }
                AppendRune(b, r);
                s = SkipCSSSpace(s[j..]);
            }
            else
            {
                var (_, n) = GoUtf8.DecodeRune(s[1..]);
                b.AddRange(s.Slice(1, n));
                s = s[(1 + n)..];
            }
        }
        return [.. b];
    }

    // utf8.EncodeRune: a surrogate or an out-of-range value is written as U+FFFD
    static void AppendRune(List<byte> b, int r)
    {
        if (r is < 0 or > 0x10FFFF or >= 0xD800 and <= 0xDFFF) r = 0xFFFD;
        Span<byte> buf = stackalloc byte[4];
        var n = new Rune(r).EncodeToUtf8(buf);
        b.AddRange(buf[..n]);
    }

    internal static bool IsHex(byte c) => c is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f' or >= (byte)'A' and <= (byte)'F';

    static int HexDecode(ReadOnlySpan<byte> s)
    {
        var n = 0;
        foreach (var c in s)
        {
            n <<= 4;
            n |= c switch
            {
                >= (byte)'0' and <= (byte)'9' => c - '0',
                >= (byte)'a' and <= (byte)'f' => c - 'a' + 10,
                _ => c - 'A' + 10,
            };
        }
        return n;
    }

    static ReadOnlySpan<byte> SkipCSSSpace(ReadOnlySpan<byte> c)
    {
        if (c.Length == 0) return c;
        switch (c[0])
        {
            case (byte)'\t' or (byte)'\n' or (byte)'\f' or (byte)' ': return c[1..];
            case (byte)'\r': return c.Length >= 2 && c[1] == '\n' ? c[2..] : c[1..];
        }
        return c;
    }

    static bool IsCSSSpace(char b) => b is '\t' or '\n' or '\f' or '\r' or ' ';

    static readonly string[] CssReplacementTable = Table((0, "\\0"), ('\t', "\\9"), ('\n', "\\a"), ('\f', "\\c"), ('\r', "\\d"),
        ('"', "\\22"), ('&', "\\26"), ('\'', "\\27"), ('(', "\\28"), (')', "\\29"), ('+', "\\2b"), ('/', "\\2f"), (':', "\\3a"),
        (';', "\\3b"), ('<', "\\3c"), ('>', "\\3e"), ('\\', "\\\\"), ('{', "\\7b"), ('}', "\\7d"));

    static string CssEscaper(GoValue[] args)
    {
        var s = Stringify(args).S;
        StringBuilder? b = null;
        var written = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var r = s[i];
            if (r >= CssReplacementTable.Length || CssReplacementTable[r].Length == 0) continue;
            var repl = CssReplacementTable[r];
            b ??= new StringBuilder(s.Length + 16);
            b.Append(s, written, i - written).Append(repl);
            written = i + 1;
            if (repl != "\\\\" && (written == s.Length || (s[written] < 0x80 && IsHex((byte)s[written])) || IsCSSSpace(s[written]))) b.Append(' ');
        }
        if (b is null) return s;
        return b.Append(s, written, s.Length - written).ToString();
    }

    static string CssValueFilter(GoValue[] args)
    {
        var (s, t) = Stringify(args);
        if (t == ContentType.Css) return s;
        var b = DecodeCSS(Encoding.UTF8.GetBytes(s));
        var id = new List<byte>(64);
        for (var i = 0; i < b.Length; i++)
        {
            var c = b[i];
            switch (c)
            {
                case 0 or (byte)'"' or (byte)'\'' or (byte)'(' or (byte)')' or (byte)'/' or (byte)';' or (byte)'@' or (byte)'['
                    or (byte)'\\' or (byte)']' or (byte)'`' or (byte)'{' or (byte)'}' or (byte)'<' or (byte)'>':
                    return FilterFailsafe;
                case (byte)'-':
                    if (i != 0 && b[i - 1] == '-') return FilterFailsafe;
                    break;
                default:
                    if (c < 0x80 && IsCSSNmchar(c)) id.Add(c is >= (byte)'A' and <= (byte)'Z' ? (byte)(c + 32) : c);
                    break;
            }
        }
        var lower = Encoding.Latin1.GetString(id.ToArray());
        if (lower.Contains("expression", StringComparison.Ordinal) || lower.Contains("mozbinding", StringComparison.Ordinal)) return FilterFailsafe;
        return GoUtf8.Decode(b);
    }

    // ---- url.go -------------------------------------------------------------------------------------------------------

    static string UrlFilter(GoValue[] args)
    {
        var (s, t) = Stringify(args);
        if (t == ContentType.Url) return s;
        return IsSafeURL(s) ? s : "#" + FilterFailsafe;
    }

    internal static bool IsSafeURL(string s)
    {
        var colon = s.IndexOf(':');
        if (colon >= 0 && !s.AsSpan(0, colon).Contains('/'))
        {
            var protocol = s[..colon];
            if (!GoEqualFold(protocol, "http") && !GoEqualFold(protocol, "https") && !GoEqualFold(protocol, "mailto")) return false;
        }
        return true;
    }

    // strings.EqualFold against an ASCII word: Unicode simple folding (ſ matches s, K matches k)
    static bool GoEqualFold(string s, string word)
    {
        var i = 0;
        foreach (var w in word)
        {
            if (i >= s.Length) return false;
            var r = GoQuote.RuneAt(s, i, out var n);
            i += n;
            if (r == w) continue;
            var f = SmrutiBase.GoRegexp.GoUnicode.SimpleFold(w);
            var match = false;
            while (f != w)
            {
                if (f == r)
                {
                    match = true;
                    break;
                }
                f = SmrutiBase.GoRegexp.GoUnicode.SimpleFold(f);
            }
            if (!match) return false;
        }
        return i == s.Length;
    }

    static string UrlProcessor(bool norm, GoValue[] args)
    {
        var (s, t) = Stringify(args);
        if (t == ContentType.Url) norm = true;
        var b = new StringBuilder();
        return ProcessURLOnto(s, norm, b) ? b.ToString() : s;
    }

    static bool ProcessURLOnto(string str, bool norm, StringBuilder b)
    {
        var s = Encoding.UTF8.GetBytes(str);
        var start = b.Length;
        var written = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            switch (c)
            {
                case (byte)'!' or (byte)'#' or (byte)'$' or (byte)'&' or (byte)'*' or (byte)'+' or (byte)',' or (byte)'/' or (byte)':'
                    or (byte)';' or (byte)'=' or (byte)'?' or (byte)'@' or (byte)'[' or (byte)']':
                    if (norm) continue;
                    break;
                case (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~':
                    continue;
                case (byte)'%':
                    if (norm && i + 2 < s.Length && IsHex(s[i + 1]) && IsHex(s[i + 2])) continue;
                    break;
                default:
                    if (c is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9') continue;
                    break;
            }
            b.Append(GoUtf8.Decode(s.AsSpan(written, i - written)));
            b.Append('%').Append(c.ToString("x2", CultureInfo.InvariantCulture));
            written = i + 1;
        }
        b.Append(GoUtf8.Decode(s.AsSpan(written)));
        _ = start;
        return written != 0;
    }

    static string SrcsetFilterAndEscaper(GoValue[] args)
    {
        var (s, t) = Stringify(args);
        switch (t)
        {
            case ContentType.Srcset:
                return s;
            case ContentType.Url:
            {
                var nb = new StringBuilder();
                if (ProcessURLOnto(s, true, nb)) s = nb.ToString();
                return s.Replace(",", "%2c", StringComparison.Ordinal);
            }
        }
        var bytes = Encoding.UTF8.GetBytes(s);
        var b = new StringBuilder();
        var written = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == ',')
            {
                FilterSrcsetElement(bytes, written, i, b);
                b.Append(',');
                written = i + 1;
            }
        }
        FilterSrcsetElement(bytes, written, bytes.Length, b);
        return b.ToString();
    }

    static readonly byte[] HtmlSpaceAndAsciiAlnumBytes = [0x00, 0x36, 0x00, 0x00, 0x01, 0x00, 0xff, 0x03, 0xfe, 0xff, 0xff, 0x07, 0xfe, 0xff, 0xff, 0x07];

    static bool IsHTMLSpace(byte c) => c <= 0x20 && (HtmlSpaceAndAsciiAlnumBytes[c >> 3] & (1 << (c & 7))) != 0;

    static bool IsHTMLSpaceOrAsciiAlnum(byte c) => c < 0x80 && (HtmlSpaceAndAsciiAlnumBytes[c >> 3] & (1 << (c & 7))) != 0;

    static void FilterSrcsetElement(byte[] s, int left, int right, StringBuilder b)
    {
        var start = left;
        while (start < right && IsHTMLSpace(s[start])) start++;
        var end = right;
        for (var i = start; i < right; i++)
        {
            if (IsHTMLSpace(s[i]))
            {
                end = i;
                break;
            }
        }
        var url = GoUtf8.Decode(s.AsSpan(start, end - start));
        if (IsSafeURL(url))
        {
            var metadataOk = true;
            for (var i = end; i < right; i++)
            {
                if (!IsHTMLSpaceOrAsciiAlnum(s[i]))
                {
                    metadataOk = false;
                    break;
                }
            }
            if (metadataOk)
            {
                b.Append(GoUtf8.Decode(s.AsSpan(left, start - left)));
                ProcessURLOnto(url, true, b);
                b.Append(GoUtf8.Decode(s.AsSpan(end, right - end)));
                return;
            }
        }
        b.Append('#').Append(FilterFailsafe);
    }
}
