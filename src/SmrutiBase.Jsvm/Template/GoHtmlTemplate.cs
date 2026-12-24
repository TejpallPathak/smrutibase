using System.Globalization;
using System.Text;
using SmrutiBase.GoHttp;

namespace SmrutiBase.Jsvm.Template;

// html/template's context parts (context.go), named as Go's stringer names them
#pragma warning disable CA1707, IDE1006 // Go's names, kept for the stringer text
internal enum HtmlState : byte
{
    stateText, stateTag, stateAttrName, stateAfterName, stateBeforeValue, stateHTMLCmt, stateRCDATA, stateAttr, stateURL,
    stateSrcset, stateJS, stateJSDqStr, stateJSSqStr, stateJSTmplLit, stateJSRegexp, stateJSBlockCmt, stateJSLineCmt,
    stateJSHTMLOpenCmt, stateJSHTMLCloseCmt, stateCSS, stateCSSDqStr, stateCSSSqStr, stateCSSDqURL, stateCSSSqURL, stateCSSURL,
    stateCSSBlockCmt, stateCSSLineCmt, stateError, stateMetaContent, stateMetaContentURL, stateDead,
}

internal enum HtmlDelim : byte { delimNone, delimDoubleQuote, delimSingleQuote, delimSpaceOrTagEnd }

internal enum HtmlUrlPart : byte { urlPartNone, urlPartPreQuery, urlPartQueryOrFrag, urlPartUnknown }

internal enum HtmlJsCtx : byte { jsCtxRegexp, jsCtxDivOp, jsCtxUnknown }

internal enum HtmlElement : byte { elementNone, elementScript, elementStyle, elementTextarea, elementTitle, elementMeta }

internal enum HtmlAttr : byte { attrNone, attrScript, attrScriptType, attrStyle, attrURL, attrSrcset, attrMetaContent }
#pragma warning restore CA1707, IDE1006

/// <summary>
/// A Go []int as the context's jsBraceDepth uses it: copies share the backing array, so an element changed through one
/// is seen by the others, and append grows the array as Go's growslice does (or writes into spare capacity).
/// </summary>
internal readonly struct GoIntSlice(int[]? arr, int len)
{
    public int[]? Arr { get; } = arr;
    public int Len { get; } = len;
    public bool IsNil => Arr is null;

    static readonly int[] Empty = [];

    public int this[int i] => Arr![i];

    public GoIntSlice Append(int v)
    {
        var arr = Arr;
        if (arr is null || Len == arr.Length)
        {
            var oldCap = arr?.Length ?? 0;
            var newCap = RoundUp(NextCap(Len + 1, oldCap));
            var grown = new int[newCap];
            if (arr is not null) Array.Copy(arr, grown, Len);
            arr = grown;
        }
        arr[Len] = v;
        return new GoIntSlice(arr, Len + 1);
    }

    public GoIntSlice Shrink() => new(Arr, Len - 1);

    /// <summary>slices.Clone: nil stays nil; otherwise a new array sized as append([]int{}, s...) sizes it.</summary>
    public GoIntSlice Clone()
    {
        if (Arr is null) return this;
        if (Len == 0) return new GoIntSlice(Empty, 0);
        var copy = new int[RoundUp(Len)];
        Array.Copy(Arr, copy, Len);
        return new GoIntSlice(copy, Len);
    }

    public bool SameItems(GoIntSlice other)
    {
        if (Len != other.Len) return false;
        for (var i = 0; i < Len; i++)
            if (Arr![i] != other.Arr![i]) return false;
        return true;
    }

    public override string ToString()
    {
        var sb = new StringBuilder("[");
        for (var i = 0; i < Len; i++) sb.Append(i == 0 ? "" : " ").Append(Arr![i].ToString(CultureInfo.InvariantCulture));
        return sb.Append(']').ToString();
    }

    // runtime.nextslicecap
    static int NextCap(int newLen, int oldCap)
    {
        var doubleCap = oldCap + oldCap;
        if (newLen > doubleCap) return newLen;
        if (oldCap < 256) return doubleCap;
        var newCap = oldCap;
        while (newCap < newLen) newCap += (newCap + 3 * 256) >> 2;
        return newCap;
    }

    static readonly int[] SizeClasses = [8, 16, 24, 32, 48, 64, 80, 96, 112, 128, 144, 160, 176, 192, 208, 224, 240, 256, 288, 320, 352, 384, 416, 448, 480, 512, 576, 640, 704, 768, 896, 1024, 1152, 1280, 1408, 1536, 1792, 2048, 2304, 2688, 3072, 3200, 3456, 4096, 4864, 5376, 6144, 6528, 6784, 6912, 8192, 9472, 9728, 10240, 10880, 12288, 13568, 14336, 16384, 18432, 19072, 20480, 21760, 24576, 27264, 28672, 32768];

    // roundupsize for 8-byte elements, in elements
    static int RoundUp(int cap)
    {
        var bytes = cap * 8;
        foreach (var size in SizeClasses)
            if (size >= bytes) return size / 8;
        return cap;
    }
}

/// <summary>html/template's context: where the escaper is in the HTML, JS, CSS or URL grammar.</summary>
internal struct HtmlContext
{
    public HtmlState State;
    public HtmlDelim Delim;
    public HtmlUrlPart UrlPart;
    public HtmlJsCtx JsCtx;
    public GoIntSlice JsBraceDepth;
    public HtmlAttr Attr;
    public HtmlElement Element;
    public Node? N;
    public HtmlTemplateError? Err;

    public static HtmlContext Error(HtmlTemplateError err) => new() { State = HtmlState.stateError, Err = err };

    public readonly override string ToString() =>
        "{" + State + " " + Delim + " " + UrlPart + " " + JsCtx + " " + JsBraceDepth + " " + Attr + " " + Element + " " + (Err is null ? "<nil>" : Err.Error()) + "}";

    public readonly bool Eq(HtmlContext d) =>
        State == d.State && Delim == d.Delim && UrlPart == d.UrlPart && JsCtx == d.JsCtx && JsBraceDepth.SameItems(d.JsBraceDepth)
        && Attr == d.Attr && Element == d.Element && ReferenceEquals(Err, d.Err);

    public readonly string Mangle(string templateName)
    {
        if (State == HtmlState.stateText) return templateName;
        var s = templateName + "$htmltemplate_" + State;
        if (Delim != HtmlDelim.delimNone) s += "_" + Delim;
        if (UrlPart != HtmlUrlPart.urlPartNone) s += "_" + UrlPart;
        if (JsCtx != HtmlJsCtx.jsCtxRegexp) s += "_" + JsCtx;
        if (!JsBraceDepth.IsNil) s += "_jsBraceDepth(" + JsBraceDepth + ")";
        if (Attr != HtmlAttr.attrNone) s += "_" + Attr;
        if (Element != HtmlElement.elementNone) s += "_" + Element;
        return s;
    }

    public readonly HtmlContext Clone()
    {
        var c = this;
        c.JsBraceDepth = JsBraceDepth.Clone();
        return c;
    }

    public static bool IsComment(HtmlState s) => s is HtmlState.stateHTMLCmt or HtmlState.stateJSBlockCmt or HtmlState.stateJSLineCmt
        or HtmlState.stateJSHTMLOpenCmt or HtmlState.stateJSHTMLCloseCmt or HtmlState.stateCSSBlockCmt or HtmlState.stateCSSLineCmt;

    public static bool IsInTag(HtmlState s) => s is HtmlState.stateTag or HtmlState.stateAttrName or HtmlState.stateAfterName
        or HtmlState.stateBeforeValue or HtmlState.stateAttr;

    public static bool IsInScriptLiteral(HtmlState s) => s is HtmlState.stateJSDqStr or HtmlState.stateJSSqStr
        or HtmlState.stateJSTmplLit or HtmlState.stateJSRegexp;
}

internal enum HtmlErrorCode { OK, ErrAmbigContext, ErrBadHTML, ErrBranchEnd, ErrEndContext, ErrNoSuchTemplate, ErrOutputContext, ErrPartialCharset, ErrPartialEscape, ErrRangeLoopReentry, ErrSlashAmbig, ErrPredefinedEscaper, ErrJSTemplate }

/// <summary>html/template's *Error: a code, the node (or line and template name) and Go's text.</summary>
internal sealed class HtmlTemplateError(HtmlErrorCode code, Node? node, string name, int line, string description)
{
    public HtmlErrorCode Code { get; } = code;
    public Node? Node { get; } = node;
    public string Name { get; set; } = name;
    public int Line { get; set; } = line;
    public string Description { get; set; } = description;

    public string Error()
    {
        if (Node is not null)
        {
            var (loc, _) = (Node.Tree ?? new ParseTree("")).ErrorContext(Node);
            return "html/template:" + loc + ": " + Description;
        }
        if (Line != 0) return "html/template:" + Name + ":" + Line.ToString(CultureInfo.InvariantCulture) + ": " + Description;
        if (Name.Length != 0) return "html/template:" + Name + ": " + Description;
        return "html/template: " + Description;
    }

    public static HtmlTemplateError Errorf(HtmlErrorCode k, Node? node, int line, string description) => new(k, node, "", line, description);
}

/// <summary>An html/template error (escaping, a bad call) thrown with Go's text.</summary>
internal sealed class HtmlTemplateException(string message) : Exception(message);

/// <summary>html/template's transition functions (transition.go) over Go's bytes.</summary>
internal static class HtmlTransitions
{
    static readonly byte[] DqEnd = "\""u8.ToArray(), SqEnd = "'"u8.ToArray(), SpaceEnd = " \t\n\f\r>"u8.ToArray();

    /// <summary>delimEnds: the bytes that end an attribute value with this delimiter.</summary>
    public static ReadOnlySpan<byte> DelimEnds(HtmlDelim d) => d switch
    {
        HtmlDelim.delimDoubleQuote => DqEnd,
        HtmlDelim.delimSingleQuote => SqEnd,
        HtmlDelim.delimSpaceOrTagEnd => SpaceEnd,
        _ => [],
    };

    // %q and %.32q of byte slices, as fmt writes them
    internal static string Fmt(string format, params byte[][] args) =>
        GoFmt.Sprintf(format, [.. args.Select(a => GoValue.Of(GoTType.Bytes, a))], null);

    static (HtmlContext, int) Err(HtmlErrorCode code, string description, int len) =>
        (HtmlContext.Error(HtmlTemplateError.Errorf(code, null, 0, description)), len);

    public static (HtmlContext C, int N) Transition(HtmlState state, HtmlContext c, ReadOnlySpan<byte> s) => state switch
    {
        HtmlState.stateText => TText(c, s),
        HtmlState.stateTag => TTag(c, s),
        HtmlState.stateAttrName => TAttrName(c, s),
        HtmlState.stateAfterName => TAfterName(c, s),
        HtmlState.stateBeforeValue => TBeforeValue(c, s),
        HtmlState.stateHTMLCmt => THTMLCmt(c, s),
        HtmlState.stateRCDATA => TSpecialTagEnd(c, s),
        HtmlState.stateAttr => (c, s.Length),
        HtmlState.stateURL or HtmlState.stateSrcset => TURL(c, s),
        HtmlState.stateMetaContent => TMetaContent(c, s),
        HtmlState.stateMetaContentURL => TMetaContentURL(c, s),
        HtmlState.stateJS => TJS(c, s),
        HtmlState.stateJSDqStr or HtmlState.stateJSSqStr or HtmlState.stateJSRegexp => TJSDelimited(c, s),
        HtmlState.stateJSTmplLit => TJSTmpl(c, s),
        HtmlState.stateJSBlockCmt or HtmlState.stateCSSBlockCmt => TBlockCmt(c, s),
        HtmlState.stateJSLineCmt or HtmlState.stateJSHTMLOpenCmt or HtmlState.stateJSHTMLCloseCmt or HtmlState.stateCSSLineCmt => TLineCmt(c, s),
        HtmlState.stateCSS => TCSS(c, s),
        HtmlState.stateCSSDqStr or HtmlState.stateCSSSqStr or HtmlState.stateCSSDqURL or HtmlState.stateCSSSqURL or HtmlState.stateCSSURL => TCSSStr(c, s),
        HtmlState.stateError => (c, s.Length),
        _ => throw new InvalidOperationException("no transition for " + state),
    };

    static (HtmlContext, int) TText(HtmlContext c, ReadOnlySpan<byte> s)
    {
        var k = 0;
        while (true)
        {
            var idx = s[k..].IndexOf((byte)'<');
            var i = k + idx;
            if (idx < 0 || i + 1 == s.Length) return (c, s.Length);
            if (i + 4 <= s.Length && s.Slice(i, 4).SequenceEqual("<!--"u8)) return (new HtmlContext { State = HtmlState.stateHTMLCmt }, i + 4);
            i++;
            var end = false;
            if (s[i] == '/')
            {
                if (i + 1 == s.Length) return (c, s.Length);
                end = true;
                i++;
            }
            var (j, e) = EatTagName(s, i);
            if (j != i)
            {
                if (end) e = HtmlElement.elementNone;
                return (new HtmlContext { State = HtmlState.stateTag, Element = e }, j);
            }
            k = j;
        }
    }

    static HtmlState ElementContentType(HtmlElement e) => e switch
    {
        HtmlElement.elementScript => HtmlState.stateJS,
        HtmlElement.elementStyle => HtmlState.stateCSS,
        HtmlElement.elementTextarea or HtmlElement.elementTitle => HtmlState.stateRCDATA,
        _ => HtmlState.stateText,
    };

    static (HtmlContext, int) TTag(HtmlContext c, ReadOnlySpan<byte> s)
    {
        var i = EatWhiteSpace(s, 0);
        if (i == s.Length) return (c, s.Length);
        if (s[i] == '>')
        {
            if (c.Element == HtmlElement.elementMeta) return (new HtmlContext { State = HtmlState.stateText }, i + 1);
            return (new HtmlContext { State = ElementContentType(c.Element), Element = c.Element }, i + 1);
        }
        var (j, err) = EatAttrName(s, i);
        if (err is not null) return (HtmlContext.Error(err), s.Length);
        var attr = HtmlAttr.attrNone;
        if (i == j) return Err(HtmlErrorCode.ErrBadHTML, Fmt("expected space, attr name, or end of tag, but got %q", s[i..].ToArray()), s.Length);
        var attrName = GoUtf8.Decode(s[i..j]).ToLowerInvariant();
        if (c.Element == HtmlElement.elementScript && attrName == "type") attr = HtmlAttr.attrScriptType;
        else if (c.Element == HtmlElement.elementMeta && attrName == "content") attr = HtmlAttr.attrMetaContent;
        else
        {
            attr = GoHtmlEscapers.AttrType(attrName) switch
            {
                ContentType.Url => HtmlAttr.attrURL,
                ContentType.Css => HtmlAttr.attrStyle,
                ContentType.JS => HtmlAttr.attrScript,
                ContentType.Srcset => HtmlAttr.attrSrcset,
                _ => HtmlAttr.attrNone,
            };
        }
        var state = j == s.Length ? HtmlState.stateAttrName : HtmlState.stateAfterName;
        return (new HtmlContext { State = state, Element = c.Element, Attr = attr }, j);
    }

    static (HtmlContext, int) TAttrName(HtmlContext c, ReadOnlySpan<byte> s)
    {
        var (i, err) = EatAttrName(s, 0);
        if (err is not null) return (HtmlContext.Error(err), s.Length);
        if (i != s.Length) c.State = HtmlState.stateAfterName;
        return (c, i);
    }

    static (HtmlContext, int) TAfterName(HtmlContext c, ReadOnlySpan<byte> s)
    {
        var i = EatWhiteSpace(s, 0);
        if (i == s.Length) return (c, s.Length);
        if (s[i] != '=')
        {
            c.State = HtmlState.stateTag;
            return (c, i);
        }
        c.State = HtmlState.stateBeforeValue;
        return (c, i + 1);
    }

    public static HtmlState AttrStartState(HtmlAttr a) => a switch
    {
        HtmlAttr.attrScript => HtmlState.stateJS,
        HtmlAttr.attrStyle => HtmlState.stateCSS,
        HtmlAttr.attrURL => HtmlState.stateURL,
        HtmlAttr.attrSrcset => HtmlState.stateSrcset,
        HtmlAttr.attrMetaContent => HtmlState.stateMetaContent,
        _ => HtmlState.stateAttr,
    };

    static (HtmlContext, int) TBeforeValue(HtmlContext c, ReadOnlySpan<byte> s)
    {
        var i = EatWhiteSpace(s, 0);
        if (i == s.Length) return (c, s.Length);
        var delim = HtmlDelim.delimSpaceOrTagEnd;
        switch (s[i])
        {
            case (byte)'\'':
                delim = HtmlDelim.delimSingleQuote;
                i++;
                break;
            case (byte)'"':
                delim = HtmlDelim.delimDoubleQuote;
                i++;
                break;
        }
        c.State = AttrStartState(c.Attr);
        c.Delim = delim;
        return (c, i);
    }

    static (HtmlContext, int) THTMLCmt(HtmlContext c, ReadOnlySpan<byte> s)
    {
        var i = s.IndexOf("-->"u8);
        if (i != -1) return (new HtmlContext(), i + 3);
        return (c, s.Length);
    }

    static ReadOnlySpan<byte> SpecialTagEndMarker(HtmlElement e) => e switch
    {
        HtmlElement.elementScript => "script"u8,
        HtmlElement.elementStyle => "style"u8,
        HtmlElement.elementTextarea => "textarea"u8,
        HtmlElement.elementTitle => "title"u8,
        _ => ""u8,
    };

    public static (HtmlContext, int) TSpecialTagEnd(HtmlContext c, ReadOnlySpan<byte> s)
    {
        if (c.Element != HtmlElement.elementNone)
        {
            if (c.Element == HtmlElement.elementScript && (HtmlContext.IsInScriptLiteral(c.State) || HtmlContext.IsComment(c.State))) return (c, s.Length);
            var i = IndexTagEnd(s, SpecialTagEndMarker(c.Element));
            if (i != -1) return (new HtmlContext(), i);
        }
        return (c, s.Length);
    }

    static int IndexTagEnd(ReadOnlySpan<byte> s, ReadOnlySpan<byte> tag)
    {
        var res = 0;
        const int plen = 2;
        while (s.Length > 0)
        {
            var i = s.IndexOf("</"u8);
            if (i == -1) return i;
            s = s[(i + plen)..];
            if (tag.Length <= s.Length && AsciiEqualFold(tag, s[..tag.Length]))
            {
                s = s[tag.Length..];
                if (s.Length > 0 && "> \t\n\f/"u8.IndexOf(s[0]) != -1) return res + i;
                res += tag.Length;
            }
            res += i + plen;
        }
        return -1;
    }

    // bytes.EqualFold where one side is ASCII letters: K and ſ fold onto k and s too
    static bool AsciiEqualFold(ReadOnlySpan<byte> ascii, ReadOnlySpan<byte> s)
    {
        if (s.Length != ascii.Length) return false;
        for (var i = 0; i < s.Length; i++)
        {
            var a = s[i];
            if (a is >= (byte)'A' and <= (byte)'Z') a = (byte)(a + 32);
            if (a != ascii[i]) return false;
        }
        return true;
    }

    static (HtmlContext, int) TURL(HtmlContext c, ReadOnlySpan<byte> s)
    {
        if (s.IndexOfAny((byte)'#', (byte)'?') >= 0) c.UrlPart = HtmlUrlPart.urlPartQueryOrFrag;
        else if (s.Length != EatWhiteSpace(s, 0) && c.UrlPart == HtmlUrlPart.urlPartNone) c.UrlPart = HtmlUrlPart.urlPartPreQuery;
        return (c, s.Length);
    }

    static (HtmlContext, int) TJS(HtmlContext c, ReadOnlySpan<byte> s)
    {
        var i = s.IndexOfAny("\"`'/{}<-#"u8);
        if (i == -1)
        {
            c.JsCtx = GoHtmlEscapers.NextJSCtx(s, c.JsCtx);
            return (c, s.Length);
        }
        c.JsCtx = GoHtmlEscapers.NextJSCtx(s[..i], c.JsCtx);
        switch (s[i])
        {
            case (byte)'"':
                c.State = HtmlState.stateJSDqStr;
                c.JsCtx = HtmlJsCtx.jsCtxRegexp;
                break;
            case (byte)'\'':
                c.State = HtmlState.stateJSSqStr;
                c.JsCtx = HtmlJsCtx.jsCtxRegexp;
                break;
            case (byte)'`':
                c.State = HtmlState.stateJSTmplLit;
                c.JsCtx = HtmlJsCtx.jsCtxRegexp;
                break;
            case (byte)'/':
                if (i + 1 < s.Length && s[i + 1] == '/')
                {
                    c.State = HtmlState.stateJSLineCmt;
                    i++;
                }
                else if (i + 1 < s.Length && s[i + 1] == '*')
                {
                    c.State = HtmlState.stateJSBlockCmt;
                    i++;
                }
                else if (c.JsCtx == HtmlJsCtx.jsCtxRegexp) c.State = HtmlState.stateJSRegexp;
                else if (c.JsCtx == HtmlJsCtx.jsCtxDivOp) c.JsCtx = HtmlJsCtx.jsCtxRegexp;
                else return Err(HtmlErrorCode.ErrSlashAmbig, Fmt("'/' could start a division or regexp: %.32q", s[i..].ToArray()), s.Length);
                break;
            case (byte)'<':
                if (i + 3 < s.Length && s.Slice(i, 4).SequenceEqual("<!--"u8))
                {
                    c.State = HtmlState.stateJSHTMLOpenCmt;
                    i += 3;
                }
                break;
            case (byte)'-':
                if (i + 2 < s.Length && s.Slice(i, 3).SequenceEqual("-->"u8))
                {
                    c.State = HtmlState.stateJSHTMLCloseCmt;
                    i += 2;
                }
                break;
            case (byte)'#':
                if (i + 1 < s.Length && s[i + 1] == '!')
                {
                    c.State = HtmlState.stateJSLineCmt;
                    i++;
                    break;
                }
                while (i + 1 < s.Length && GoHtmlEscapers.IsJSIdentPart(s[i + 1])) i++;
                c.JsCtx = HtmlJsCtx.jsCtxDivOp;
                break;
            case (byte)'{':
                if (c.JsBraceDepth.Len == 0)
                {
                    c.JsCtx = GoHtmlEscapers.NextJSCtx(s.Slice(i, 1), c.JsCtx);
                    return (c, i + 1);
                }
                c.JsBraceDepth.Arr![c.JsBraceDepth.Len - 1]++;
                c.JsCtx = GoHtmlEscapers.NextJSCtx(s.Slice(i, 1), c.JsCtx);
                break;
            case (byte)'}':
                if (c.JsBraceDepth.Len == 0)
                {
                    c.JsCtx = GoHtmlEscapers.NextJSCtx(s.Slice(i, 1), c.JsCtx);
                    return (c, i + 1);
                }
                c.JsBraceDepth.Arr![c.JsBraceDepth.Len - 1]--;
                if (c.JsBraceDepth[c.JsBraceDepth.Len - 1] >= 0)
                {
                    c.JsCtx = GoHtmlEscapers.NextJSCtx(s.Slice(i, 1), c.JsCtx);
                    return (c, i + 1);
                }
                c.JsBraceDepth = c.JsBraceDepth.Shrink();
                c.State = HtmlState.stateJSTmplLit;
                break;
        }
        return (c, i + 1);
    }

    static (HtmlContext, int) TJSTmpl(HtmlContext c, ReadOnlySpan<byte> s)
    {
        var k = 0;
        while (true)
        {
            var idx = s[k..].IndexOfAny("`\\$"u8);
            if (idx < 0) break;
            var i = k + idx;
            switch (s[i])
            {
                case (byte)'\\':
                    i++;
                    if (i == s.Length) return Err(HtmlErrorCode.ErrPartialEscape, Fmt("unfinished escape sequence in JS string: %q", s.ToArray()), s.Length);
                    break;
                case (byte)'$':
                    if (s.Length >= i + 2 && s[i + 1] == '{')
                    {
                        c.JsBraceDepth = c.JsBraceDepth.Append(0);
                        c.State = HtmlState.stateJS;
                        c.JsCtx = HtmlJsCtx.jsCtxRegexp;
                        return (c, i + 2);
                    }
                    break;
                case (byte)'`':
                    c.State = HtmlState.stateJS;
                    return (c, i + 1);
            }
            k = i + 1;
        }
        return (c, s.Length);
    }

    static (HtmlContext, int) TJSDelimited(HtmlContext c, ReadOnlySpan<byte> s)
    {
        var specials = c.State switch
        {
            HtmlState.stateJSSqStr => "\\'"u8,
            HtmlState.stateJSRegexp => "\\/[]"u8,
            _ => "\\\""u8,
        };
        var k = 0;
        var inCharset = false;
        while (true)
        {
            var idx = s[k..].IndexOfAny(specials);
            if (idx < 0) break;
            var i = k + idx;
            switch (s[i])
            {
                case (byte)'\\':
                    i++;
                    if (i == s.Length) return Err(HtmlErrorCode.ErrPartialEscape, Fmt("unfinished escape sequence in JS string: %q", s.ToArray()), s.Length);
                    break;
                case (byte)'[':
                    inCharset = true;
                    break;
                case (byte)']':
                    inCharset = false;
                    break;
                case (byte)'/':
                    if (i > 0 && i + 7 <= s.Length && AsciiEqualFold("</script"u8, s.Slice(i - 1, 8))) i++;
                    else if (!inCharset)
                    {
                        c.State = HtmlState.stateJS;
                        c.JsCtx = HtmlJsCtx.jsCtxDivOp;
                        return (c, i + 1);
                    }
                    break;
                default:
                    if (!inCharset)
                    {
                        c.State = HtmlState.stateJS;
                        c.JsCtx = HtmlJsCtx.jsCtxDivOp;
                        return (c, i + 1);
                    }
                    break;
            }
            k = i + 1;
        }
        if (inCharset) return Err(HtmlErrorCode.ErrPartialCharset, Fmt("unfinished JS regexp charset: %q", s.ToArray()), s.Length);
        return (c, s.Length);
    }

    static (HtmlContext, int) TBlockCmt(HtmlContext c, ReadOnlySpan<byte> s)
    {
        var i = s.IndexOf("*/"u8);
        if (i == -1) return (c, s.Length);
        c.State = c.State == HtmlState.stateJSBlockCmt ? HtmlState.stateJS : HtmlState.stateCSS;
        return (c, i + 2);
    }

    /// <summary>bytes.IndexAny for line ends: \n \r, and U+2028 U+2029 when unicode is set (JS); \f for CSS.</summary>
    public static int IndexLineEnd(ReadOnlySpan<byte> s, bool js)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var b = s[i];
            if (b is (byte)'\n' or (byte)'\r') return i;
            if (!js && b == '\f') return i;
            if (js && b == 0xE2 && i + 2 < s.Length && s[i + 1] == 0x80 && s[i + 2] is 0xA8 or 0xA9) return i;
        }
        return -1;
    }

    static (HtmlContext, int) TLineCmt(HtmlContext c, ReadOnlySpan<byte> s)
    {
        var js = c.State != HtmlState.stateCSSLineCmt;
        var i = IndexLineEnd(s, js);
        if (i == -1) return (c, s.Length);
        c.State = js ? HtmlState.stateJS : HtmlState.stateCSS;
        return (c, i);
    }

    static bool IsCssWs(byte b) => b is (byte)'\t' or (byte)'\n' or (byte)'\f' or (byte)'\r' or (byte)' ';

    static (HtmlContext, int) TCSS(HtmlContext c, ReadOnlySpan<byte> s)
    {
        var k = 0;
        while (true)
        {
            var idx = s[k..].IndexOfAny("(\"'/"u8);
            if (idx < 0) return (c, s.Length);
            var i = k + idx;
            switch (s[i])
            {
                case (byte)'(':
                {
                    var p = s[..i];
                    while (p.Length > 0 && IsCssWs(p[^1])) p = p[..^1];
                    if (GoHtmlEscapers.EndsWithCSSKeyword(p, "url"))
                    {
                        var rest = s[(i + 1)..];
                        var t = 0;
                        while (t < rest.Length && IsCssWs(rest[t])) t++;
                        var j = i + 1 + t;
                        if (j != s.Length && s[j] == '"')
                        {
                            c.State = HtmlState.stateCSSDqURL;
                            j++;
                        }
                        else if (j != s.Length && s[j] == '\'')
                        {
                            c.State = HtmlState.stateCSSSqURL;
                            j++;
                        }
                        else c.State = HtmlState.stateCSSURL;
                        return (c, j);
                    }
                    break;
                }
                case (byte)'/':
                    if (i + 1 < s.Length)
                    {
                        if (s[i + 1] == '/')
                        {
                            c.State = HtmlState.stateCSSLineCmt;
                            return (c, i + 2);
                        }
                        if (s[i + 1] == '*')
                        {
                            c.State = HtmlState.stateCSSBlockCmt;
                            return (c, i + 2);
                        }
                    }
                    break;
                case (byte)'"':
                    c.State = HtmlState.stateCSSDqStr;
                    return (c, i + 1);
                case (byte)'\'':
                    c.State = HtmlState.stateCSSSqStr;
                    return (c, i + 1);
            }
            k = i + 1;
        }
    }

    static (HtmlContext, int) TCSSStr(HtmlContext c, ReadOnlySpan<byte> s)
    {
        var endAndEsc = c.State switch
        {
            HtmlState.stateCSSDqStr or HtmlState.stateCSSDqURL => "\\\""u8,
            HtmlState.stateCSSSqStr or HtmlState.stateCSSSqURL => "\\'"u8,
            _ => "\\\t\n\f\r )"u8,
        };
        var k = 0;
        while (true)
        {
            var idx = s[k..].IndexOfAny(endAndEsc);
            if (idx < 0)
            {
                var (c2, nread) = TURL(c, GoHtmlEscapers.DecodeCSS(s[k..]));
                return (c2, k + nread);
            }
            var i = k + idx;
            if (s[i] == '\\')
            {
                i++;
                if (i == s.Length) return Err(HtmlErrorCode.ErrPartialEscape, Fmt("unfinished escape sequence in CSS string: %q", s.ToArray()), s.Length);
            }
            else
            {
                c.State = HtmlState.stateCSS;
                return (c, i + 1);
            }
            (c, _) = TURL(c, GoHtmlEscapers.DecodeCSS(s[..(i + 1)]));
            k = i + 1;
        }
    }

    static (HtmlContext, int) TMetaContent(HtmlContext c, ReadOnlySpan<byte> s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (i + 3 <= s.Length - 1 && AsciiEqualFold("url"u8, s.Slice(i, 3)))
            {
                var j = EatWhiteSpace(s, i + 3);
                if (j < s.Length && s[j] == '=')
                {
                    c.State = HtmlState.stateMetaContentURL;
                    return (c, j + 1);
                }
            }
        }
        return (c, s.Length);
    }

    static (HtmlContext, int) TMetaContentURL(HtmlContext c, ReadOnlySpan<byte> s)
    {
        var i = s.IndexOf((byte)';');
        if (i >= 0)
        {
            c.State = HtmlState.stateMetaContent;
            return (c, i + 1);
        }
        return (c, s.Length);
    }

    static (int, HtmlTemplateError?) EatAttrName(ReadOnlySpan<byte> s, int i)
    {
        for (var j = i; j < s.Length; j++)
        {
            switch (s[j])
            {
                case (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\f' or (byte)'\r' or (byte)'=' or (byte)'>':
                    return (j, null);
                case (byte)'\'' or (byte)'"' or (byte)'<':
                    return (-1, HtmlTemplateError.Errorf(HtmlErrorCode.ErrBadHTML, null, 0, Fmt("%q in attribute name: %.32q", s.Slice(j, 1).ToArray(), s.ToArray())));
            }
        }
        return (s.Length, null);
    }

    static bool AsciiAlpha(byte c) => c is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z';

    static bool AsciiAlphaNum(byte c) => AsciiAlpha(c) || c is >= (byte)'0' and <= (byte)'9';

    static (int, HtmlElement) EatTagName(ReadOnlySpan<byte> s, int i)
    {
        if (i == s.Length || !AsciiAlpha(s[i])) return (i, HtmlElement.elementNone);
        var j = i + 1;
        while (j < s.Length)
        {
            var x = s[j];
            if (AsciiAlphaNum(x))
            {
                j++;
                continue;
            }
            if ((x == ':' || x == '-') && j + 1 < s.Length && AsciiAlphaNum(s[j + 1]))
            {
                j += 2;
                continue;
            }
            break;
        }
        var name = Encoding.Latin1.GetString(s[i..j]).ToLowerInvariant();
        var e = name switch
        {
            "script" => HtmlElement.elementScript,
            "style" => HtmlElement.elementStyle,
            "textarea" => HtmlElement.elementTextarea,
            "title" => HtmlElement.elementTitle,
            "meta" => HtmlElement.elementMeta,
            _ => HtmlElement.elementNone,
        };
        return (j, e);
    }

    public static int EatWhiteSpace(ReadOnlySpan<byte> s, int i)
    {
        for (var j = i; j < s.Length; j++)
            if (s[j] is not ((byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\f' or (byte)'\r')) return j;
        return s.Length;
    }
}

/// <summary>html/template's escaper (escape.go): computes each action's context and the escapers it needs.</summary>
internal sealed class HtmlEscaper(HtmlNamespace ns)
{
    readonly HtmlNamespace _ns = ns;
    Dictionary<string, HtmlContext> _output = new(StringComparer.Ordinal);
    readonly Dictionary<string, TextTemplate> _derived = new(StringComparer.Ordinal);
    Dictionary<string, bool> _called = new(StringComparer.Ordinal);
    Dictionary<ActionNode, string[]> _actionNodeEdits = new(ReferenceEqualityComparer.Instance);
    Dictionary<TemplateNode, string> _templateNodeEdits = new(ReferenceEqualityComparer.Instance);
    Dictionary<TextNode, byte[]> _textNodeEdits = new(ReferenceEqualityComparer.Instance);
    RangeContext? _rangeContext;

    sealed class RangeContext(RangeContext? outer)
    {
        public RangeContext? Outer { get; } = outer;
        public List<HtmlContext> Breaks { get; } = [];
        public List<HtmlContext> Continues { get; } = [];
    }

    sealed class ReferenceEqualityComparer : IEqualityComparer<object>, IEqualityComparer<ActionNode>, IEqualityComparer<TemplateNode>, IEqualityComparer<TextNode>
    {
        public static readonly ReferenceEqualityComparer Instance = new();
        public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
        public int GetHashCode(object obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        public bool Equals(ActionNode? x, ActionNode? y) => ReferenceEquals(x, y);
        public int GetHashCode(ActionNode obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        public bool Equals(TemplateNode? x, TemplateNode? y) => ReferenceEquals(x, y);
        public int GetHashCode(TemplateNode obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        public bool Equals(TextNode? x, TextNode? y) => ReferenceEquals(x, y);
        public int GetHashCode(TextNode obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }

    static readonly HashSet<string> PredefinedEscapers = new(StringComparer.Ordinal) { "html", "urlquery" };

    static readonly Dictionary<string, string> EquivEscapers = new(StringComparer.Ordinal)
    {
        ["_html_template_attrescaper"] = "html",
        ["_html_template_htmlescaper"] = "html",
        ["_html_template_rcdataescaper"] = "html",
        ["_html_template_urlescaper"] = "urlquery",
        ["_html_template_urlnormalizer"] = "urlquery",
    };

    static readonly Dictionary<string, HashSet<string>> RedundantFuncs = new(StringComparer.Ordinal)
    {
        ["_html_template_commentescaper"] = ["_html_template_attrescaper", "_html_template_htmlescaper"],
        ["_html_template_cssescaper"] = ["_html_template_attrescaper"],
        ["_html_template_jsregexpescaper"] = ["_html_template_attrescaper"],
        ["_html_template_jsstrescaper"] = ["_html_template_attrescaper"],
        ["_html_template_jstmpllitescaper"] = ["_html_template_attrescaper"],
        ["_html_template_urlescaper"] = ["_html_template_urlnormalizer"],
    };

    /// <summary>escapeTemplate: escapes the named template from the text context; an error is kept on the template.</summary>
    public static HtmlTemplateError? EscapeTemplate(HtmlTemplate tmpl, Node node, string name)
    {
        var (c, _) = tmpl.Ns.Esc.EscapeTree(new HtmlContext(), node, name, 0);
        HtmlTemplateError? err = null;
        if (c.Err is not null)
        {
            err = c.Err;
            c.Err.Name = name;
        }
        else if (c.State != HtmlState.stateText)
            err = new HtmlTemplateError(HtmlErrorCode.ErrEndContext, null, name, 0, "ends in a non-text context: " + c);
        if (err is not null)
        {
            if (tmpl.Ns.Set.TryGetValue(name, out var t))
            {
                t.EscapeErr = err;
                t.Text.Tree = null;
                t.Tree = null;
            }
            return err;
        }
        tmpl.Ns.Esc.Commit();
        if (tmpl.Ns.Set.TryGetValue(name, out var ok))
        {
            ok.EscapeErr = HtmlTemplate.EscapeOK;
            ok.Tree = ok.Text.Tree;
        }
        return null;
    }

    HtmlContext Escape(HtmlContext c, Node n)
    {
        switch (n)
        {
            case ActionNode a:
                return EscapeAction(c, a);
            case BreakNode:
                c.N = n;
                _rangeContext!.Breaks.Add(c);
                return new HtmlContext { State = HtmlState.stateDead };
            case CommentNode:
                return c;
            case ContinueNode:
                c.N = n;
                _rangeContext!.Continues.Add(c);
                return new HtmlContext { State = HtmlState.stateDead };
            case BranchNode b:
                return EscapeBranch(c, b, b.Type switch { NodeType.If => "if", NodeType.Range => "range", _ => "with" });
            case ListNode l:
                return EscapeList(c, l);
            case TemplateNode t:
                return EscapeTemplateNode(c, t);
            case TextNode t:
                return EscapeText(c, t);
        }
        throw new InvalidOperationException("escaping " + n + " is unimplemented");
    }

    HtmlContext EscapeAction(HtmlContext c, ActionNode n)
    {
        if (n.Pipe.Decl.Count != 0) return c;
        c = Nudge(c);
        for (var pos = 0; pos < n.Pipe.Cmds.Count; pos++)
        {
            if (n.Pipe.Cmds[pos].Args[0] is not IdentifierNode node) continue;
            var ident = node.Ident;
            if (PredefinedEscapers.Contains(ident))
            {
                if (pos < n.Pipe.Cmds.Count - 1 || (c.State == HtmlState.stateAttr && c.Delim == HtmlDelim.delimSpaceOrTagEnd && ident == "html"))
                    return HtmlContext.Error(HtmlTemplateError.Errorf(HtmlErrorCode.ErrPredefinedEscaper, n, n.Line, "predefined escaper " + GoQuote.Quote(ident) + " disallowed in template"));
            }
        }
        var s = new List<string>(3);
        switch (c.State)
        {
            case HtmlState.stateError:
                return c;
            case HtmlState.stateURL or HtmlState.stateCSSDqStr or HtmlState.stateCSSSqStr or HtmlState.stateCSSDqURL or HtmlState.stateCSSSqURL or HtmlState.stateCSSURL:
                switch (c.UrlPart)
                {
                    case HtmlUrlPart.urlPartNone:
                        s.Add("_html_template_urlfilter");
                        goto case HtmlUrlPart.urlPartPreQuery;
                    case HtmlUrlPart.urlPartPreQuery:
                        s.Add(c.State is HtmlState.stateCSSDqStr or HtmlState.stateCSSSqStr ? "_html_template_cssescaper" : "_html_template_urlnormalizer");
                        break;
                    case HtmlUrlPart.urlPartQueryOrFrag:
                        s.Add("_html_template_urlescaper");
                        break;
                    case HtmlUrlPart.urlPartUnknown:
                        return HtmlContext.Error(HtmlTemplateError.Errorf(HtmlErrorCode.ErrAmbigContext, n, n.Line, n + " appears in an ambiguous context within a URL"));
                }
                break;
            case HtmlState.stateMetaContent:
                break;
            case HtmlState.stateMetaContentURL:
                s.Add("_html_template_urlfilter");
                break;
            case HtmlState.stateJS:
                s.Add("_html_template_jsvalescaper");
                c.JsCtx = HtmlJsCtx.jsCtxDivOp;
                break;
            case HtmlState.stateJSDqStr or HtmlState.stateJSSqStr:
                s.Add("_html_template_jsstrescaper");
                break;
            case HtmlState.stateJSTmplLit:
                s.Add("_html_template_jstmpllitescaper");
                break;
            case HtmlState.stateJSRegexp:
                s.Add("_html_template_jsregexpescaper");
                break;
            case HtmlState.stateCSS:
                s.Add("_html_template_cssvaluefilter");
                break;
            case HtmlState.stateText:
                s.Add("_html_template_htmlescaper");
                break;
            case HtmlState.stateRCDATA:
                s.Add("_html_template_rcdataescaper");
                break;
            case HtmlState.stateAttr:
                break;
            case HtmlState.stateAttrName or HtmlState.stateTag:
                c.State = HtmlState.stateAttrName;
                s.Add("_html_template_htmlnamefilter");
                break;
            case HtmlState.stateSrcset:
                s.Add("_html_template_srcsetescaper");
                break;
            default:
                if (HtmlContext.IsComment(c.State)) s.Add("_html_template_commentescaper");
                else throw new InvalidOperationException("unexpected state " + c.State);
                break;
        }
        switch (c.Delim)
        {
            case HtmlDelim.delimNone:
                break;
            case HtmlDelim.delimSpaceOrTagEnd:
                s.Add("_html_template_nospaceescaper");
                break;
            default:
                s.Add("_html_template_attrescaper");
                break;
        }
        EditActionNode(n, [.. s]);
        return c;
    }

    static void EnsurePipelineContains(PipeNode p, string[] s)
    {
        if (s.Length == 0) return;
        var pipelineLen = p.Cmds.Count;
        if (pipelineLen > 0)
        {
            var lastCmd = p.Cmds[pipelineLen - 1];
            if (lastCmd.Args[0] is IdentifierNode idNode)
            {
                var esc = idNode.Ident;
                if (PredefinedEscapers.Contains(esc))
                {
                    if (p.Cmds.Count == 1 && lastCmd.Args.Count > 1)
                    {
                        lastCmd.Args[0] = new IdentifierNode(lastCmd.Args[0].Pos, null, "_eval_args_");
                        p.Cmds = AppendCmd(p.Cmds, NewIdentCmd(esc, p.Pos));
                        pipelineLen++;
                    }
                    var dup = false;
                    for (var i = 0; i < s.Length; i++)
                    {
                        if (NormalizeEscFn(esc) == NormalizeEscFn(s[i]))
                        {
                            s[i] = idNode.Ident;
                            dup = true;
                        }
                    }
                    if (dup) pipelineLen--;
                }
            }
        }
        var newCmds = new List<CommandNode>(pipelineLen + s.Length);
        var insertedIdents = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < pipelineLen; i++)
        {
            var cmd = p.Cmds[i];
            newCmds.Add(cmd);
            if (cmd.Args[0] is IdentifierNode id) insertedIdents.Add(NormalizeEscFn(id.Ident));
        }
        foreach (var name in s)
            if (!insertedIdents.Contains(NormalizeEscFn(name))) newCmds = AppendCmd(newCmds, NewIdentCmd(name, p.Pos));
        p.Cmds = newCmds;
    }

    static string NormalizeEscFn(string e) => EquivEscapers.TryGetValue(e, out var norm) ? norm : e;

    static List<CommandNode> AppendCmd(List<CommandNode> cmds, CommandNode cmd)
    {
        if (cmds.Count != 0 && cmds[^1].Args[0] is IdentifierNode last && cmd.Args[0] is IdentifierNode next
            && RedundantFuncs.TryGetValue(last.Ident, out var red) && red.Contains(next.Ident))
            return cmds;
        var list = new List<CommandNode>(cmds) { cmd };
        return list;
    }

    static CommandNode NewIdentCmd(string identifier, int pos)
    {
        var cmd = new CommandNode(0, null);
        cmd.Args.Add(new IdentifierNode(pos, null, identifier));
        return cmd;
    }

    static HtmlContext Nudge(HtmlContext c)
    {
        switch (c.State)
        {
            case HtmlState.stateTag:
                c.State = HtmlState.stateAttrName;
                break;
            case HtmlState.stateBeforeValue:
                c.State = HtmlTransitions.AttrStartState(c.Attr);
                c.Delim = HtmlDelim.delimSpaceOrTagEnd;
                c.Attr = HtmlAttr.attrNone;
                break;
            case HtmlState.stateAfterName:
                c.State = HtmlState.stateAttrName;
                c.Attr = HtmlAttr.attrNone;
                break;
        }
        return c;
    }

    static HtmlContext Join(HtmlContext a, HtmlContext b, Node? node, string nodeName)
    {
        if (a.State == HtmlState.stateError) return a;
        if (b.State == HtmlState.stateError) return b;
        if (a.State == HtmlState.stateDead) return b;
        if (b.State == HtmlState.stateDead) return a;
        if (a.Eq(b)) return a;
        var c = a;
        c.UrlPart = b.UrlPart;
        if (c.Eq(b))
        {
            c.UrlPart = HtmlUrlPart.urlPartUnknown;
            return c;
        }
        c = a;
        c.JsCtx = b.JsCtx;
        if (c.Eq(b))
        {
            c.JsCtx = HtmlJsCtx.jsCtxUnknown;
            return c;
        }
        var na = Nudge(a);
        var nb = Nudge(b);
        if (!(na.Eq(a) && nb.Eq(b)))
        {
            var e = Join(na, nb, node, nodeName);
            if (e.State != HtmlState.stateError) return e;
        }
        return HtmlContext.Error(HtmlTemplateError.Errorf(HtmlErrorCode.ErrBranchEnd, node, 0, "{{" + nodeName + "}} branches end in different contexts: " + a + ", " + b));
    }

    HtmlContext EscapeBranch(HtmlContext c, BranchNode n, string nodeName)
    {
        if (nodeName == "range") _rangeContext = new RangeContext(_rangeContext);
        var c0 = EscapeList(c.Clone(), n.List);
        if (nodeName == "range")
        {
            if (c0.State != HtmlState.stateError) c0 = JoinRange(c0, _rangeContext!);
            _rangeContext = _rangeContext!.Outer;
            if (c0.State == HtmlState.stateError) return c0;
            _rangeContext = new RangeContext(_rangeContext);
            var (c1, _) = EscapeListConditionally(c0, n.List, null);
            c0 = Join(c0, c1, n, nodeName);
            if (c0.State == HtmlState.stateError)
            {
                _rangeContext = _rangeContext.Outer;
                c0.Err!.Line = n.Line;
                c0.Err.Description = "on range loop re-entry: " + c0.Err.Description;
                return c0;
            }
            c0 = JoinRange(c0, _rangeContext);
            _rangeContext = _rangeContext.Outer;
            if (c0.State == HtmlState.stateError) return c0;
        }
        var c2 = EscapeList(c.Clone(), n.ElseList);
        return Join(c0, c2, n, nodeName);
    }

    static HtmlContext JoinRange(HtmlContext c0, RangeContext rc)
    {
        foreach (var c in rc.Breaks)
        {
            c0 = Join(c0, c, c.N, "range");
            if (c0.State == HtmlState.stateError)
            {
                c0.Err!.Line = ((BreakNode)c.N!).Line;
                c0.Err.Description = "at range loop break: " + c0.Err.Description;
                return c0;
            }
        }
        foreach (var c in rc.Continues)
        {
            c0 = Join(c0, c, c.N, "range");
            if (c0.State == HtmlState.stateError)
            {
                c0.Err!.Line = ((ContinueNode)c.N!).Line;
                c0.Err.Description = "at range loop continue: " + c0.Err.Description;
                return c0;
            }
        }
        return c0;
    }

    HtmlContext EscapeList(HtmlContext c, ListNode? n)
    {
        if (n is null) return c;
        if (!QuickJs.JsVm.HasHostStackRoom()) throw new HtmlTemplateException("html/template: template nesting is too deep");
        foreach (var m in n.Nodes)
        {
            c = Escape(c, m);
            if (c.State == HtmlState.stateDead) break;
        }
        return c;
    }

    (HtmlContext, bool) EscapeListConditionally(HtmlContext c, ListNode n, Func<HtmlEscaper, HtmlContext, bool>? filter)
    {
        var e1 = new HtmlEscaper(_ns) { _rangeContext = _rangeContext };
        foreach (var (k, v) in _output) e1._output[k] = v;
        c = e1.EscapeList(c, n);
        var ok = filter is not null && filter(e1, c);
        if (ok)
        {
            foreach (var (k, v) in e1._output) _output[k] = v;
            foreach (var (k, v) in e1._derived) _derived[k] = v;
            foreach (var (k, v) in e1._called) _called[k] = v;
            foreach (var (k, v) in e1._actionNodeEdits) EditActionNode(k, v);
            foreach (var (k, v) in e1._templateNodeEdits) EditTemplateNode(k, v);
            foreach (var (k, v) in e1._textNodeEdits) EditTextNode(k, v);
        }
        return (c, ok);
    }

    HtmlContext EscapeTemplateNode(HtmlContext c, TemplateNode n)
    {
        var (c1, name) = EscapeTree(c, n, n.Name, n.Line);
        if (name != n.Name) EditTemplateNode(n, name);
        return c1;
    }

    (HtmlContext, string) EscapeTree(HtmlContext c, Node node, string name, int line)
    {
        var dname = c.Mangle(name);
        _called[dname] = true;
        if (_output.TryGetValue(dname, out var outCtx)) return (outCtx, dname);
        var t = Template(name);
        if (t is null)
        {
            if (_ns.Set.ContainsKey(name))
                return (HtmlContext.Error(HtmlTemplateError.Errorf(HtmlErrorCode.ErrNoSuchTemplate, node, line, GoQuote.Quote(name) + " is an incomplete or empty template")), dname);
            return (HtmlContext.Error(HtmlTemplateError.Errorf(HtmlErrorCode.ErrNoSuchTemplate, node, line, "no such template " + GoQuote.Quote(name))), dname);
        }
        if (dname != name)
        {
            var dt = Template(dname);
            if (dt is null)
            {
                dt = TextTemplate.New(dname);
                dt.Tree = new ParseTree(dname) { Root = t.Root!.CopyList() };
                _derived[dname] = dt;
            }
            t = dt;
        }
        return (ComputeOutCtx(c, t), dname);
    }

    HtmlContext ComputeOutCtx(HtmlContext c, TextTemplate t)
    {
        var (c1, ok) = EscapeTemplateBody(c, t);
        if (!ok)
        {
            var (c2, ok2) = EscapeTemplateBody(c1, t);
            if (ok2)
            {
                c1 = c2;
                ok = true;
            }
        }
        if (!ok && c1.State != HtmlState.stateError)
            return HtmlContext.Error(HtmlTemplateError.Errorf(HtmlErrorCode.ErrOutputContext, t.Tree!.Root, 0, "cannot compute output context for template " + t.Name));
        return c1;
    }

    (HtmlContext, bool) EscapeTemplateBody(HtmlContext c, TextTemplate t)
    {
        bool Filter(HtmlEscaper e1, HtmlContext c1)
        {
            if (c1.State == HtmlState.stateError) return false;
            if (!e1._called.ContainsKey(t.Name)) return true;
            return c.Eq(c1);
        }
        _output[t.Name] = c;
        return EscapeListConditionally(c, t.Tree!.Root!, Filter);
    }

    // (?i)<(script|/script|!--): the special tags inside a JS literal written as \x3C...
    static bool ContainsSpecialScriptTag(ReadOnlySpan<byte> s)
    {
        for (var i = 0; i < s.Length; i++)
            if (s[i] == '<' && SpecialTagLength(s, i + 1) > 0) return true;
        return false;
    }

    static int SpecialTagLength(ReadOnlySpan<byte> s, int i)
    {
        var rest = s[i..];
        if (rest.StartsWith("!--"u8)) return 3;
        if (rest.Length >= 6 && FoldScript(rest[..6])) return 6;
        if (rest.Length >= 7 && rest[0] == '/' && FoldScript(rest[1..7])) return 7;
        return 0;
    }

    // "script" under (?i): ASCII letters either case, and ſ (C5 BF) for s
    static bool FoldScript(ReadOnlySpan<byte> w)
    {
        for (var k = 0; k < 6; k++)
        {
            var c = w[k];
            if (c is >= (byte)'A' and <= (byte)'Z') c = (byte)(c + 32);
            if (c != "script"[k]) return false;
        }
        return true;
    }

    static byte[] EscapeSpecialScriptTags(ReadOnlySpan<byte> s)
    {
        var b = new List<byte>(s.Length + 8);
        for (var i = 0; i < s.Length;)
        {
            if (s[i] == '<' && SpecialTagLength(s, i + 1) is var n and > 0)
            {
                b.AddRange("\\x3C"u8);
                b.AddRange(s.Slice(i + 1, n));
                i += 1 + n;
                continue;
            }
            b.Add(s[i]);
            i++;
        }
        return [.. b];
    }

    HtmlContext EscapeText(HtmlContext c, TextNode n)
    {
        var s = Encoding.UTF8.GetBytes(n.Text);
        var written = 0;
        var i = 0;
        var b = new List<byte>();
        while (i != s.Length)
        {
            var (c1, nread) = ContextAfterText(c, s.AsSpan(i));
            var i1 = i + nread;
            if (c.State is HtmlState.stateText or HtmlState.stateRCDATA)
            {
                var end = i1;
                if (c1.State != c.State)
                {
                    for (var j = end - 1; j >= i; j--)
                    {
                        if (s[j] == '<')
                        {
                            end = j;
                            break;
                        }
                    }
                }
                for (var j = i; j < end; j++)
                {
                    if (s[j] == '<' && !StartsWithDoctype(s.AsSpan(j)))
                    {
                        b.AddRange(s.AsSpan(written, j - written));
                        b.AddRange("&lt;"u8);
                        written = j + 1;
                    }
                }
            }
            else if (HtmlContext.IsComment(c.State) && c.Delim == HtmlDelim.delimNone)
            {
                switch (c.State)
                {
                    case HtmlState.stateJSBlockCmt:
                        b.Add(HtmlTransitions.IndexLineEnd(s.AsSpan(written, i1 - written), js: true) >= 0 ? (byte)'\n' : (byte)' ');
                        break;
                    case HtmlState.stateCSSBlockCmt:
                        b.Add((byte)' ');
                        break;
                }
                written = i1;
            }
            if (c.State != c1.State && HtmlContext.IsComment(c1.State) && c1.Delim == HtmlDelim.delimNone)
            {
                var cs = i1 - 2;
                if (c1.State is HtmlState.stateHTMLCmt or HtmlState.stateJSHTMLOpenCmt) cs -= 2;
                else if (c1.State == HtmlState.stateJSHTMLCloseCmt) cs -= 1;
                b.AddRange(s.AsSpan(written, cs - written));
                written = i1;
            }
            if (HtmlContext.IsInScriptLiteral(c.State) && ContainsSpecialScriptTag(s.AsSpan(i, i1 - i)))
            {
                b.AddRange(s.AsSpan(written, i - written));
                b.AddRange(EscapeSpecialScriptTags(s.AsSpan(i, i1 - i)));
                written = i1;
            }
            if (i == i1 && c.State == c1.State)
                throw new InvalidOperationException("infinite loop from " + c + " to " + c1);
            c = c1;
            i = i1;
        }
        if (written != 0 && c.State != HtmlState.stateError)
        {
            if (!HtmlContext.IsComment(c.State) || c.Delim != HtmlDelim.delimNone) b.AddRange(s.AsSpan(written));
            EditTextNode(n, [.. b]);
        }
        return c;
    }

    // bytes.HasPrefix(bytes.ToUpper(s), "<!DOCTYPE")
    static bool StartsWithDoctype(ReadOnlySpan<byte> s)
    {
        const string doctype = "<!DOCTYPE";
        if (s.Length < doctype.Length) return false;
        for (var k = 0; k < doctype.Length; k++)
        {
            var c = s[k];
            if (c is >= (byte)'a' and <= (byte)'z') c = (byte)(c - 32);
            if (c != doctype[k]) return false;
        }
        return true;
    }

    static (HtmlContext, int) ContextAfterText(HtmlContext c, ReadOnlySpan<byte> s)
    {
        if (c.Delim == HtmlDelim.delimNone)
        {
            var (c1, i0) = HtmlTransitions.TSpecialTagEnd(c, s);
            if (i0 == 0) return (c1, 0);
            return HtmlTransitions.Transition(c.State, c, s[..i0]);
        }
        var i = s.IndexOfAny(HtmlTransitions.DelimEnds(c.Delim));
        if (i == -1) i = s.Length;
        if (c.Delim == HtmlDelim.delimSpaceOrTagEnd)
        {
            var j = s[..i].IndexOfAny("\"'<=`"u8);
            if (j >= 0)
                return (HtmlContext.Error(HtmlTemplateError.Errorf(HtmlErrorCode.ErrBadHTML, null, 0,
                    HtmlTransitions.Fmt("%q in unquoted attr: %q", s.Slice(j, 1).ToArray(), s[..i].ToArray()))), s.Length);
        }
        if (i == s.Length)
        {
            var u = Encoding.UTF8.GetBytes(Mail.HtmlTokenizer.Unescape(s.ToArray(), false)).AsSpan();
            while (u.Length != 0)
            {
                var (c1, i1) = HtmlTransitions.Transition(c.State, c, u);
                c = c1;
                u = u[i1..];
            }
            return (c, s.Length);
        }
        var element = c.Element;
        if (c.State == HtmlState.stateAttr && c.Element == HtmlElement.elementScript && c.Attr == HtmlAttr.attrScriptType && !GoHtmlEscapers.IsJSType(GoUtf8.Decode(s[..i])))
            element = HtmlElement.elementNone;
        if (c.Delim != HtmlDelim.delimSpaceOrTagEnd) i++;
        return (new HtmlContext { State = HtmlState.stateTag, Element = element }, i);
    }

    void EditActionNode(ActionNode n, string[] cmds)
    {
        if (!_actionNodeEdits.TryAdd(n, cmds)) throw new InvalidOperationException("node " + n + " shared between templates");
    }

    void EditTemplateNode(TemplateNode n, string callee)
    {
        if (!_templateNodeEdits.TryAdd(n, callee)) throw new InvalidOperationException("node " + n + " shared between templates");
    }

    void EditTextNode(TextNode n, byte[] text)
    {
        if (!_textNodeEdits.TryAdd(n, text)) throw new InvalidOperationException("node " + n + " shared between templates");
    }

    /// <summary>commit: the escapers added to the set's funcs, the derived templates added, and every edit applied.</summary>
    void Commit()
    {
        foreach (var name in _output.Keys) Template(name)?.Funcs(GoHtmlEscapers.FuncMap);
        var tmpl = ArbitraryTemplate();
        foreach (var t in _derived.Values) tmpl.Text.AddParseTree(t.Name, t.Tree!);
        foreach (var (n, s) in _actionNodeEdits) EnsurePipelineContains(n.Pipe, s);
        foreach (var (n, name) in _templateNodeEdits) n.Name = name;
        foreach (var (n, s) in _textNodeEdits) n.Text = GoUtf8.Decode(s);
        _called = new Dictionary<string, bool>(StringComparer.Ordinal);
        _actionNodeEdits = new Dictionary<ActionNode, string[]>(ReferenceEqualityComparer.Instance);
        _templateNodeEdits = new Dictionary<TemplateNode, string>(ReferenceEqualityComparer.Instance);
        _textNodeEdits = new Dictionary<TextNode, byte[]>(ReferenceEqualityComparer.Instance);
    }

    TextTemplate? Template(string name) => ArbitraryTemplate().Text.Lookup(name) ?? _derived.GetValueOrDefault(name);

    HtmlTemplate ArbitraryTemplate()
    {
        foreach (var t in _ns.Set.Values) return t;
        throw new InvalidOperationException("no templates in name space");
    }
}

/// <summary>The templates an html/template set shares (nameSpace), guarded by its lock.</summary>
internal sealed class HtmlNamespace
{
    public readonly object Lock = new();
    public readonly Dictionary<string, HtmlTemplate> Set = new(StringComparer.Ordinal);
    public bool Escaped;
    public HtmlEscaper Esc = null!;
}

/// <summary>
/// html/template's Template (template.go) over the text/template port: parsing, ParseFiles and ParseFS, and Execute,
/// which escapes the template once, then runs it. Errors are thrown with Go's text.
/// </summary>
internal sealed class HtmlTemplate
{
    /// <summary>escapeOK: the template escaped without error.</summary>
    public static readonly object EscapeOK = new();

    public object? EscapeErr;
    public TextTemplate Text;
    public ParseTree? Tree;
    public HtmlNamespace Ns;

    HtmlTemplate(TextTemplate text, HtmlNamespace ns)
    {
        Text = text;
        Ns = ns;
    }

    public string Name => Text.Name;

    public static HtmlTemplate New(string name)
    {
        var ns = new HtmlNamespace();
        ns.Esc = new HtmlEscaper(ns);
        var tmpl = new HtmlTemplate(TextTemplate.New(name), ns);
        ns.Set[name] = tmpl;
        return tmpl;
    }

    public HtmlTemplate NewNamed(string name)
    {
        lock (Ns.Lock) return NewLocked(name);
    }

    HtmlTemplate NewLocked(string name)
    {
        var tmpl = new HtmlTemplate(Text.NewAssociated(name), Ns);
        if (Ns.Set.TryGetValue(name, out var existing))
        {
            var empty = New(existing.Name);
            existing.EscapeErr = empty.EscapeErr;
            existing.Text = empty.Text;
            existing.Tree = empty.Tree;
            existing.Ns = empty.Ns;
        }
        Ns.Set[name] = tmpl;
        return tmpl;
    }

    public HtmlTemplate Funcs(IEnumerable<KeyValuePair<string, GoValue>> funcMap)
    {
        Text.Funcs(funcMap);
        return this;
    }

    void CheckCanParse()
    {
        lock (Ns.Lock)
            if (Ns.Escaped) throw new HtmlTemplateException("html/template: cannot Parse after Execute");
    }

    public HtmlTemplate Parse(string text)
    {
        CheckCanParse();
        var ret = Text.Parse(text);
        lock (Ns.Lock)
        {
            foreach (var v in ret.Templates())
            {
                var name = v.Name;
                if (!Ns.Set.TryGetValue(name, out var tmpl)) tmpl = NewLocked(name);
                tmpl.Text = v;
                tmpl.Tree = v.Tree;
            }
        }
        return this;
    }

    /// <summary>ParseFiles: each file parsed into the set, named by its base name (os.ReadFile's errors as Go's).</summary>
    public HtmlTemplate ParseFiles(string[] filenames) => ParseFilesWith(filenames, f => (GoFilepath.Base(f), GoOs.ReadFile(f)));

    HtmlTemplate ParseFilesWith(string[] filenames, Func<string, (string Name, byte[] Bytes)> readFile)
    {
        CheckCanParse();
        if (filenames.Length == 0) throw new HtmlTemplateException("html/template: no files named in call to ParseFiles");
        foreach (var filename in filenames)
        {
            var (name, b) = readFile(filename);
            var s = GoUtf8.Decode(b);
            var tmpl = name == Name ? this : NewNamed(name);
            tmpl.Parse(s);
        }
        return this;
    }

    /// <summary>ParseFS: the files matching each pattern in the file system (io/fs's Glob), parsed as ParseFiles does.</summary>
    public HtmlTemplate ParseFS(IGoFS fsys, string[] patterns)
    {
        var filenames = new List<string>();
        foreach (var pattern in patterns)
        {
            var list = FsGlob(fsys, pattern);
            if (list.Count == 0)
                throw new HtmlTemplateException("template: pattern matches no files: " + (GoQuote.CanBackquote(pattern) ? "`" + pattern + "`" : GoQuote.Quote(pattern)));
            filenames.AddRange(list);
        }
        return ParseFilesWith([.. filenames], f => (PathBase(f), fsys.ReadFile(f)));
    }

    /// <summary>Execute: escapes the template the first time, then runs it.</summary>
    public string Execute(GoValue data, IGoHostResolver? hosts)
    {
        Escape();
        return Text.Execute(data, hosts);
    }

    void Escape()
    {
        lock (Ns.Lock)
        {
            Ns.Escaped = true;
            if (EscapeErr is null)
            {
                if (Tree is null) throw new HtmlTemplateException("template: " + GoQuote.Quote(Name) + " is an incomplete or empty template");
                if (HtmlEscaper.EscapeTemplate(this, Text.Root!, Name) is { } err) throw new HtmlTemplateException(err.Error());
            }
            else if (EscapeErr != EscapeOK) throw new HtmlTemplateException(((HtmlTemplateError)EscapeErr).Error());
        }
    }

    // ---- io/fs's Glob and the path package ---------------------------------------------------------------------------

    /// <summary>fs.Glob: the names matching the pattern (slash-separated, path.Match's rules); a bad pattern throws.</summary>
    internal static List<string> FsGlob(IGoFS fsys, string pattern) => GlobWithLimit(fsys, pattern, 0) ?? [];

    static List<string>? GlobWithLimit(IGoFS fsys, string pattern, int depth)
    {
        if (depth > 10000) throw GoFilepath.ErrBadPattern;
        GoFilepath.PathMatch(pattern, "");
        if (!HasMeta(pattern))
        {
            try
            {
                fsys.Stat(pattern);
            }
            catch (GoNetError)
            {
                return null;
            }
            return [pattern];
        }
        var slash = pattern.LastIndexOf('/');
        var dir = pattern[..(slash + 1)];
        var file = pattern[(slash + 1)..];
        dir = dir.Length == 0 ? "." : dir[..^1];
        if (!HasMeta(dir)) return Glob(fsys, dir, file, null);
        if (dir == pattern) throw GoFilepath.ErrBadPattern;
        var m = GlobWithLimit(fsys, dir, depth + 1);
        List<string>? matches = null;
        foreach (var d in m ?? []) matches = Glob(fsys, d, file, matches);
        return matches;
    }

    static List<string>? Glob(IGoFS fsys, string dir, string pattern, List<string>? matches)
    {
        List<GoDirEntry> infos;
        try
        {
            infos = fsys.ReadDir(dir);
        }
        catch (GoNetError)
        {
            return matches;
        }
        foreach (var info in infos)
        {
            var n = info.Name;
            if (GoFilepath.PathMatch(pattern, n)) (matches ??= []).Add(PathJoin(dir, n));
        }
        return matches;
    }

    static bool HasMeta(string path) => path.AsSpan().IndexOfAny("*?[\\") >= 0;

    /// <summary>path.Base.</summary>
    internal static string PathBase(string path)
    {
        if (path.Length == 0) return ".";
        path = path.TrimEnd('/');
        var i = path.LastIndexOf('/');
        if (i >= 0) path = path[(i + 1)..];
        return path.Length == 0 ? "/" : path;
    }

    // path.Join(dir, name): the joined path, cleaned
    static string PathJoin(string dir, string name)
    {
        if (dir.Length == 0) return PathClean(name);
        if (name.Length == 0) return PathClean(dir);
        return PathClean(dir + "/" + name);
    }

    /// <summary>path.Clean.</summary>
    internal static string PathClean(string path)
    {
        if (path.Length == 0) return ".";
        var rooted = path[0] == '/';
        var parts = new List<string>();
        foreach (var part in path.Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0 && parts[^1] != "..") parts.RemoveAt(parts.Count - 1);
                else if (!rooted) parts.Add("..");
                continue;
            }
            parts.Add(part);
        }
        var s = string.Join('/', parts);
        if (rooted) return "/" + s;
        return s.Length == 0 ? "." : s;
    }
}
