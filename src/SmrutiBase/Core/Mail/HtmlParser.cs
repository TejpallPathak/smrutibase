using System.Text;

namespace SmrutiBase.Mail;

internal enum HtmlNodeType { Error, Text, Document, Element, Comment, Doctype, Raw, ScopeMarker }

/// <summary>
/// A node of golang.org/x/net/html's tree. Atom stands for Go's DataAtom: the element's tag name as the token had
/// it (comparing names gives the same answers as comparing atoms, since the parser only compares with known tags).
/// </summary>
internal sealed class HtmlNode
{
    public HtmlNode? Parent, FirstChild, LastChild, PrevSibling, NextSibling;
    public HtmlNodeType Type;
    public string Atom = "";
    public string Data = "";
    public string Namespace = "";
    public List<HtmlAttr> Attr = [];

    public void InsertBefore(HtmlNode newChild, HtmlNode? oldChild)
    {
        if (newChild.Parent is not null || newChild.PrevSibling is not null || newChild.NextSibling is not null)
            throw new HtmlParseException("html: InsertBefore called for an attached child Node");
        HtmlNode? prev, next;
        if (oldChild is not null) (prev, next) = (oldChild.PrevSibling, oldChild);
        else (prev, next) = (LastChild, null);
        if (prev is not null) prev.NextSibling = newChild;
        else FirstChild = newChild;
        if (next is not null) next.PrevSibling = newChild;
        else LastChild = newChild;
        newChild.Parent = this;
        newChild.PrevSibling = prev;
        newChild.NextSibling = next;
    }

    public void AppendChild(HtmlNode c)
    {
        if (c.Parent is not null || c.PrevSibling is not null || c.NextSibling is not null)
            throw new HtmlParseException("html: AppendChild called for an attached child Node");
        var last = LastChild;
        if (last is not null) last.NextSibling = c;
        else FirstChild = c;
        LastChild = c;
        c.Parent = this;
        c.PrevSibling = last;
    }

    public void RemoveChild(HtmlNode c)
    {
        if (c.Parent != this) throw new HtmlParseException("html: RemoveChild called for a non-child Node");
        if (FirstChild == c) FirstChild = c.NextSibling;
        if (c.NextSibling is not null) c.NextSibling.PrevSibling = c.PrevSibling;
        if (LastChild == c) LastChild = c.PrevSibling;
        if (c.PrevSibling is not null) c.PrevSibling.NextSibling = c.NextSibling;
        c.Parent = null;
        c.PrevSibling = null;
        c.NextSibling = null;
    }

    /// <summary>clone: type, atom, data and a copy of the attributes (not the namespace, as in Go).</summary>
    public HtmlNode Clone() => new() { Type = Type, Atom = Atom, Data = Data, Attr = [.. Attr] };
}

/// <summary>The parser panicked (Go's Parse turns that into an error, and html2Text then gives no plain text).</summary>
internal sealed class HtmlParseException(string message) : Exception(message);

/// <summary>
/// A port of golang.org/x/net/html's Parse (parse.go, v0.65.0): the HTML5 tree construction with its insertion
/// modes, the active formatting elements and the adoption agency steps, foster parenting, templates and foreign
/// (SVG and MathML) content. Fragment parsing is left out (html2Text doesn't use it), and so are the SVG and MathML
/// attribute renames, which change no element names, text or href.
/// </summary>
internal sealed class HtmlParser
{
    private delegate bool Mode(HtmlParser p);

    private readonly HtmlTokenizer _tokenizer;
    private HtmlToken _tok = new();
    private bool _hasSelfClosingToken;
    private readonly HtmlNode _doc = new() { Type = HtmlNodeType.Document };
    private readonly List<HtmlNode> _oe = [];
    private readonly List<HtmlNode> _afe = [];
    private HtmlNode? _head, _form;
    private readonly bool _scripting = true;
    private bool _framesetOk = true;
    private readonly List<Mode> _templateStack = [];
    private Mode _im = InitialIM;
    private Mode? _originalIm;
    private bool _fosterParenting;
    private bool _quirks;

    private static readonly HtmlNode ScopeMarker = new() { Type = HtmlNodeType.ScopeMarker };
    private const string Whitespace = " \t\r\n\f";
    private static readonly char[] WhitespaceChars = [.. Whitespace];

    private HtmlParser(byte[] html) => _tokenizer = new HtmlTokenizer(html);

    /// <summary>html.Parse: the document tree, or an HtmlParseException where Go's parser panics.</summary>
    public static HtmlNode Parse(byte[] html)
    {
        var p = new HtmlParser(html);
        while (true)
        {
            var n = Top(p._oe);
            p._tokenizer.AllowCData(n is not null && n.Namespace != "");
            p._tokenizer.Next();
            p._tok = p._tokenizer.Token();
            var end = p._tok.Type == HtmlTokenType.Error;
            p.ParseCurrentToken();
            if (end) return p._doc;
        }
    }

    // ---- stacks ----

    private static HtmlNode? Top(List<HtmlNode> s) => s.Count > 0 ? s[^1] : null;

    private static T Pop<T>(List<T> s)
    {
        var n = s[^1];
        s.RemoveAt(s.Count - 1);
        return n;
    }

    private static int IndexOf(List<HtmlNode> s, HtmlNode n)
    {
        for (var i = s.Count - 1; i >= 0; i--)
            if (s[i] == n) return i;
        return -1;
    }

    private static void Remove(List<HtmlNode> s, HtmlNode n)
    {
        var i = IndexOf(s, n);
        if (i >= 0) s.RemoveAt(i);
    }

    private bool OeContains(string atom)
    {
        foreach (var n in _oe)
            if (n.Atom == atom && n.Namespace == "") return true;
        return false;
    }

    private static void Truncate(List<HtmlNode> s, int length)
    {
        if (length < s.Count) s.RemoveRange(length, s.Count - length);
    }

    private HtmlNode TopNode() => Top(_oe) ?? _doc;

    // ---- scopes ----

    private enum Scope { Default, ListItem, Button, Table, TableRow, TableBody }

    private static readonly string[] DefaultStopHtml = ["applet", "caption", "html", "table", "td", "th", "marquee", "object", "template", "select"];
    private static readonly string[] DefaultStopMath = ["annotation-xml", "mi", "mn", "mo", "ms", "mtext"];
    private static readonly string[] DefaultStopSvg = ["desc", "foreignObject", "title"];

    private bool PopUntil(Scope s, params string[] matchTags)
    {
        var i = IndexOfElementInScope(s, matchTags);
        if (i == -1) return false;
        Truncate(_oe, i);
        return true;
    }

    private int IndexOfElementInScope(Scope s, params string[] matchTags)
    {
        for (var i = _oe.Count - 1; i >= 0; i--)
        {
            var tagAtom = _oe[i].Atom;
            if (_oe[i].Namespace == "")
            {
                if (Array.IndexOf(matchTags, tagAtom) >= 0) return i;
                switch (s)
                {
                    case Scope.Default: break;
                    case Scope.ListItem:
                        if (tagAtom is "ol" or "ul") return -1;
                        break;
                    case Scope.Button:
                        if (tagAtom == "button") return -1;
                        break;
                    case Scope.Table:
                        if (tagAtom is "html" or "table" or "template") return -1;
                        break;
                    default:
                        throw new HtmlParseException($"html: internal error: indexOfElementInScope unknown scope: {(int)s}");
                }
            }
            if (s is Scope.Default or Scope.ListItem or Scope.Button)
            {
                var stop = _oe[i].Namespace switch { "" => DefaultStopHtml, "math" => DefaultStopMath, "svg" => DefaultStopSvg, _ => [] };
                if (Array.IndexOf(stop, tagAtom) >= 0) return -1;
            }
        }
        return -1;
    }

    private bool ElementInScope(Scope s, params string[] matchTags) => IndexOfElementInScope(s, matchTags) != -1;

    private void ClearStackToContext(Scope s)
    {
        for (var i = _oe.Count - 1; i >= 0; i--)
        {
            var tagAtom = _oe[i].Atom;
            var stop = s switch
            {
                Scope.Table => tagAtom is "html" or "table" or "template",
                Scope.TableRow => tagAtom is "html" or "tr" or "template",
                Scope.TableBody => tagAtom is "html" or "tbody" or "tfoot" or "thead" or "template",
                _ => throw new HtmlParseException($"html: internal error: clearStackToContext unknown scope: {(int)s}"),
            };
            if (stop)
            {
                Truncate(_oe, i + 1);
                return;
            }
        }
    }

    private void ParseGenericRawTextElement()
    {
        AddElement();
        _originalIm = _im;
        _im = TextIM;
    }

    private void GenerateImpliedEndTags(params string[] exceptions)
    {
        int i;
        for (i = _oe.Count - 1; i >= 0; i--)
        {
            var n = _oe[i];
            if (n.Type != HtmlNodeType.Element) break;
            if (n.Atom is "dd" or "dt" or "li" or "optgroup" or "option" or "p" or "rb" or "rp" or "rt" or "rtc")
            {
                if (Array.IndexOf(exceptions, n.Data) >= 0) break;
                continue;
            }
            break;
        }
        Truncate(_oe, i + 1);
    }

    // ---- insertion ----

    private void AddChild(HtmlNode n)
    {
        if (ShouldFosterParent()) FosterParent(n);
        else TopNode().AppendChild(n);
        if (n.Type == HtmlNodeType.Element) InsertOpenElement(n);
    }

    private void InsertOpenElement(HtmlNode n)
    {
        _oe.Add(n);
        if (_oe.Count > 512) throw new HtmlParseException("html: open stack of elements exceeds 512 nodes");
    }

    private bool ShouldFosterParent() => _fosterParenting && TopNode().Atom is "table" or "tbody" or "tfoot" or "thead" or "tr";

    private void FosterParent(HtmlNode n)
    {
        HtmlNode? table = null, parent, prev, template = null;
        int i, j;
        for (i = _oe.Count - 1; i >= 0; i--)
        {
            if (_oe[i].Atom == "table")
            {
                table = _oe[i];
                break;
            }
        }
        for (j = _oe.Count - 1; j >= 0; j--)
        {
            if (_oe[j].Atom == "template")
            {
                template = _oe[j];
                break;
            }
        }
        if (template is not null && (table is null || j > i))
        {
            template.AppendChild(n);
            return;
        }
        parent = table is null ? _oe[0] : table.Parent;
        parent ??= _oe[i - 1];
        prev = table is not null ? table.PrevSibling : parent.LastChild;
        if (prev is not null && prev.Type == HtmlNodeType.Text && n.Type == HtmlNodeType.Text)
        {
            prev.Data += n.Data;
            return;
        }
        parent.InsertBefore(n, table);
    }

    private void AddText(string text)
    {
        if (text.Length == 0) return;
        if (ShouldFosterParent())
        {
            FosterParent(new HtmlNode { Type = HtmlNodeType.Text, Data = text });
            return;
        }
        var t = TopNode();
        if (t.LastChild is { Type: HtmlNodeType.Text } n)
        {
            n.Data += text;
            return;
        }
        AddChild(new HtmlNode { Type = HtmlNodeType.Text, Data = text });
    }

    private static int AttrCompare(HtmlAttr a, HtmlAttr b)
    {
        var c = string.CompareOrdinal(a.Namespace, b.Namespace);
        if (c != 0) return c;
        c = string.CompareOrdinal(a.Key, b.Key);
        return c != 0 ? c : string.CompareOrdinal(a.Val, b.Val);
    }

    private void AddElement() => AddChild(new HtmlNode { Type = HtmlNodeType.Element, Atom = _tok.Data, Data = _tok.Data, Attr = _tok.Attr });

    private void AddFormattingElement()
    {
        var tagAtom = _tok.Atom();
        var attr = _tok.Attr;
        AddElement();
        // Implement the Noah's Ark clause, but with three per family instead of two.
        attr.Sort(AttrCompare);
        var identicalElements = 0;
        for (var i = _afe.Count - 1; i >= 0; i--)
        {
            var n = _afe[i];
            if (n.Type == HtmlNodeType.ScopeMarker) break;
            if (n.Type != HtmlNodeType.Element || n.Namespace != "" || n.Atom != tagAtom) continue;
            if (!n.Attr.SequenceEqual(attr)) continue;
            identicalElements++;
            if (identicalElements >= 3) Remove(_afe, n);
        }
        var top = TopNode();
        top.Attr.Sort(AttrCompare);
        _afe.Add(top);
    }

    private void ClearActiveFormattingElements()
    {
        while (true)
        {
            if (_afe.Count == 0) throw new HtmlParseException("runtime error: index out of range [-1]");
            var n = Pop(_afe);
            if (_afe.Count == 0 || n.Type == HtmlNodeType.ScopeMarker) return;
        }
    }

    private void ReconstructActiveFormattingElements()
    {
        var n = Top(_afe);
        if (n is null) return;
        if (n.Type == HtmlNodeType.ScopeMarker || IndexOf(_oe, n) != -1) return;
        var i = _afe.Count - 1;
        while (n.Type != HtmlNodeType.ScopeMarker && IndexOf(_oe, n) == -1)
        {
            if (i == 0)
            {
                i = -1;
                break;
            }
            i--;
            n = _afe[i];
        }
        while (true)
        {
            i++;
            var clone = _afe[i].Clone();
            AddChild(clone);
            _afe[i] = clone;
            if (i == _afe.Count - 1) break;
        }
    }

    private void AcknowledgeSelfClosingTag() => _hasSelfClosingToken = false;

    private void SetOriginalIM()
    {
        if (_originalIm is not null) throw new HtmlParseException("html: bad parser state: originalIM was set twice");
        _originalIm = _im;
    }

    private void ResetInsertionMode()
    {
        for (var i = _oe.Count - 1; i >= 0; i--)
        {
            var n = _oe[i];
            var last = i == 0;
            switch (n.Atom)
            {
                case "td" or "th": _im = InCellIM; break;
                case "tr": _im = InRowIM; break;
                case "tbody" or "thead" or "tfoot": _im = InTableBodyIM; break;
                case "caption": _im = InCaptionIM; break;
                case "colgroup": _im = InColumnGroupIM; break;
                case "table": _im = InTableIM; break;
                case "template":
                    if (n.Namespace != "") continue;
                    _im = _templateStack.Count > 0 ? _templateStack[^1] : null!;
                    break;
                case "head": _im = InHeadIM; break;
                case "body": _im = InBodyIM; break;
                case "frameset": _im = InFramesetIM; break;
                case "html": _im = _head is null ? BeforeHeadIM : AfterHeadIM; break;
                default:
                    if (last)
                    {
                        _im = InBodyIM;
                        return;
                    }
                    continue;
            }
            return;
        }
    }

    private void AddComment() => AddChild(new HtmlNode { Type = HtmlNodeType.Comment, Data = _tok.Data });

    private static string TrimLeftWs(string s) => s.TrimStart(WhitespaceChars);

    // ---- insertion modes ----

    private static bool InitialIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Text:
                p._tok.Data = TrimLeftWs(p._tok.Data);
                if (p._tok.Data.Length == 0) return true; // it was all whitespace, so ignore it
                break;
            case HtmlTokenType.Comment:
                p._doc.AppendChild(new HtmlNode { Type = HtmlNodeType.Comment, Data = p._tok.Data });
                return true;
            case HtmlTokenType.Doctype:
                var (n, quirks) = ParseDoctype(p._tok.Data);
                p._doc.AppendChild(n);
                p._quirks = quirks;
                p._im = BeforeHtmlIM;
                return true;
        }
        p._quirks = true;
        p._im = BeforeHtmlIM;
        return false;
    }

    private static bool BeforeHtmlIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Doctype:
                return true;
            case HtmlTokenType.Text:
                p._tok.Data = TrimLeftWs(p._tok.Data);
                if (p._tok.Data.Length == 0) return true;
                break;
            case HtmlTokenType.StartTag:
                if (p._tok.Atom() == "html")
                {
                    p.AddElement();
                    p._im = BeforeHeadIM;
                    return true;
                }
                break;
            case HtmlTokenType.EndTag:
                if (p._tok.Atom() is "head" or "body" or "html" or "br")
                {
                    p.ParseImpliedToken(HtmlTokenType.StartTag, "html");
                    return false;
                }
                return true;
            case HtmlTokenType.Comment:
                p._doc.AppendChild(new HtmlNode { Type = HtmlNodeType.Comment, Data = p._tok.Data });
                return true;
        }
        p.ParseImpliedToken(HtmlTokenType.StartTag, "html");
        return false;
    }

    private static bool BeforeHeadIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Text:
                p._tok.Data = TrimLeftWs(p._tok.Data);
                if (p._tok.Data.Length == 0) return true;
                break;
            case HtmlTokenType.StartTag:
                switch (p._tok.Atom())
                {
                    case "head":
                        p.AddElement();
                        p._head = p.TopNode();
                        p._im = InHeadIM;
                        return true;
                    case "html":
                        return InBodyIM(p);
                }
                break;
            case HtmlTokenType.EndTag:
                if (p._tok.Atom() is "head" or "body" or "html" or "br")
                {
                    p.ParseImpliedToken(HtmlTokenType.StartTag, "head");
                    return false;
                }
                return true;
            case HtmlTokenType.Comment:
                p.AddComment();
                return true;
            case HtmlTokenType.Doctype:
                return true;
        }
        p.ParseImpliedToken(HtmlTokenType.StartTag, "head");
        return false;
    }

    private static bool InHeadIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Text:
            {
                var s = TrimLeftWs(p._tok.Data);
                if (s.Length < p._tok.Data.Length)
                {
                    // Add the initial whitespace to the current node.
                    p.AddText(p._tok.Data[..(p._tok.Data.Length - s.Length)]);
                    if (s.Length == 0) return true;
                    p._tok.Data = s;
                }
                break;
            }
            case HtmlTokenType.StartTag:
                switch (p._tok.Atom())
                {
                    case "html":
                        return InBodyIM(p);
                    case "base" or "basefont" or "bgsound" or "link" or "meta":
                        p.AddElement();
                        Pop(p._oe);
                        p.AcknowledgeSelfClosingTag();
                        return true;
                    case "noscript":
                        if (p._scripting)
                        {
                            p.ParseGenericRawTextElement();
                            return true;
                        }
                        p.AddElement();
                        p._im = InHeadNoscriptIM;
                        // Don't let the tokenizer go into raw text mode when scripting is disabled.
                        p._tokenizer.NextIsNotRawText();
                        return true;
                    case "script" or "title":
                        p.AddElement();
                        p.SetOriginalIM();
                        p._im = TextIM;
                        return true;
                    case "noframes" or "style":
                        p.ParseGenericRawTextElement();
                        return true;
                    case "head":
                        return true; // ignore the token
                    case "template":
                        // TODO in Go: remove this divergence from the HTML5 spec.
                        foreach (var e in p._oe)
                        {
                            if (e.Namespace != "")
                            {
                                p._im = IgnoreTheRemainingTokens;
                                return true;
                            }
                        }
                        p.AddElement();
                        p._afe.Add(ScopeMarker);
                        p._framesetOk = false;
                        p._im = InTemplateIM;
                        p._templateStack.Add(InTemplateIM);
                        return true;
                }
                break;
            case HtmlTokenType.EndTag:
                switch (p._tok.Atom())
                {
                    case "head":
                        Pop(p._oe);
                        p._im = AfterHeadIM;
                        return true;
                    case "body" or "html" or "br":
                        p.ParseImpliedToken(HtmlTokenType.EndTag, "head");
                        return false;
                    case "template":
                        if (!p.OeContains("template")) return true;
                        // TODO in Go: remove this further divergence from the HTML5 spec.
                        p.GenerateImpliedEndTags();
                        for (var i = p._oe.Count - 1; i >= 0; i--)
                        {
                            if (p._oe[i] is { Namespace: "", Atom: "template" })
                            {
                                Truncate(p._oe, i);
                                break;
                            }
                        }
                        p.ClearActiveFormattingElements();
                        Pop(p._templateStack);
                        p.ResetInsertionMode();
                        return true;
                    default:
                        return true; // ignore the token
                }
            case HtmlTokenType.Comment:
                p.AddComment();
                return true;
            case HtmlTokenType.Doctype:
                return true;
        }
        p.ParseImpliedToken(HtmlTokenType.EndTag, "head");
        return false;
    }

    private static bool InHeadNoscriptIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Doctype:
                return true;
            case HtmlTokenType.StartTag:
                switch (p._tok.Atom())
                {
                    case "html":
                        return InBodyIM(p);
                    case "basefont" or "bgsound" or "link" or "meta" or "noframes" or "style":
                        return InHeadIM(p);
                    case "head":
                        return true;
                    case "noscript":
                        // Don't let the tokenizer go into raw text mode even when a <noscript> tag is in "in head noscript" insertion mode.
                        p._tokenizer.NextIsNotRawText();
                        return true; // ignore the token
                }
                break;
            case HtmlTokenType.EndTag:
                if (p._tok.Atom() is not ("noscript" or "br")) return true;
                break;
            case HtmlTokenType.Text:
                if (TrimLeftWs(p._tok.Data).Length == 0) return InHeadIM(p); // it was all whitespace
                break;
            case HtmlTokenType.Comment:
                return InHeadIM(p);
        }
        Pop(p._oe);
        if (p.TopNode().Atom != "head") throw new HtmlParseException("html: the new current node will be a head element.");
        p._im = InHeadIM;
        return p._tok.Atom() == "noscript";
    }

    private static bool AfterHeadIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Text:
            {
                var s = TrimLeftWs(p._tok.Data);
                if (s.Length < p._tok.Data.Length)
                {
                    p.AddText(p._tok.Data[..(p._tok.Data.Length - s.Length)]);
                    if (s.Length == 0) return true;
                    p._tok.Data = s;
                }
                break;
            }
            case HtmlTokenType.StartTag:
                switch (p._tok.Atom())
                {
                    case "html":
                        return InBodyIM(p);
                    case "body":
                        p.AddElement();
                        p._framesetOk = false;
                        p._im = InBodyIM;
                        return true;
                    case "frameset":
                        p.AddElement();
                        p._im = InFramesetIM;
                        return true;
                    case "base" or "basefont" or "bgsound" or "link" or "meta" or "noframes" or "script" or "style" or "template" or "title":
                    {
                        var head = p._head!;
                        p.InsertOpenElement(head);
                        try { return InHeadIM(p); }
                        finally { Remove(p._oe, head); }
                    }
                    case "head":
                        return true;
                }
                break;
            case HtmlTokenType.EndTag:
                switch (p._tok.Atom())
                {
                    case "body" or "html" or "br":
                        break; // drop down to creating an implied <body> tag
                    case "template":
                        return InHeadIM(p);
                    default:
                        return true;
                }
                break;
            case HtmlTokenType.Comment:
                p.AddComment();
                return true;
            case HtmlTokenType.Doctype:
                return true;
        }
        p.ParseImpliedToken(HtmlTokenType.StartTag, "body");
        p._framesetOk = true;
        if (p._tok.Type == HtmlTokenType.Error)
        {
            // Stop parsing.
            return true;
        }
        return false;
    }

    /// <summary>copyAttributes: adds the token's attributes that the element doesn't have yet.</summary>
    private static void CopyAttributes(HtmlNode dst, HtmlToken src)
    {
        if (src.Attr.Count == 0) return;
        var attr = new HashSet<string>(dst.Attr.Select(t => t.Key));
        foreach (var t in src.Attr)
            if (attr.Add(t.Key)) dst.Attr.Add(t);
    }

    private static bool InBodyIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Text:
            {
                var d = p._tok.Data;
                var n = Top(p._oe)!;
                if (n.Atom is "pre" or "listing" && n.FirstChild is null)
                {
                    // Ignore a newline at the start of a <pre> block.
                    if (d.Length > 0 && d[0] == '\r') d = d[1..];
                    if (d.Length > 0 && d[0] == '\n') d = d[1..];
                }
                d = d.Replace("\0", "");
                if (d.Length == 0) return true;
                p.ReconstructActiveFormattingElements();
                p.AddText(d);
                if (p._framesetOk && TrimLeftWs(d).Length > 0)
                {
                    // There were non-whitespace characters inserted.
                    p._framesetOk = false;
                }
                break;
            }
            case HtmlTokenType.StartTag:
                switch (p._tok.Atom())
                {
                    case "html":
                        if (p.OeContains("template")) return true;
                        CopyAttributes(p._oe[0], p._tok);
                        break;
                    case "base" or "basefont" or "bgsound" or "link" or "meta" or "noframes" or "script" or "style" or "template" or "title":
                        return InHeadIM(p);
                    case "body":
                        if (p.OeContains("template")) return true;
                        if (p._oe.Count >= 2)
                        {
                            var body = p._oe[1];
                            if (body.Type == HtmlNodeType.Element && body.Atom == "body")
                            {
                                p._framesetOk = false;
                                CopyAttributes(body, p._tok);
                            }
                        }
                        break;
                    case "frameset":
                    {
                        if (!p._framesetOk || p._oe.Count < 2 || p._oe[1].Atom != "body") return true; // ignore the token
                        var body = p._oe[1];
                        body.Parent?.RemoveChild(body);
                        Truncate(p._oe, 1);
                        p.AddElement();
                        p._im = InFramesetIM;
                        return true;
                    }
                    case "address" or "article" or "aside" or "blockquote" or "center" or "details" or "dialog" or "dir" or "div" or "dl"
                        or "fieldset" or "figcaption" or "figure" or "footer" or "header" or "hgroup" or "main" or "menu" or "nav" or "ol"
                        or "p" or "search" or "section" or "summary" or "ul":
                        p.PopUntil(Scope.Button, "p");
                        p.AddElement();
                        break;
                    case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                        p.PopUntil(Scope.Button, "p");
                        if (p.TopNode().Atom is "h1" or "h2" or "h3" or "h4" or "h5" or "h6") Pop(p._oe);
                        p.AddElement();
                        break;
                    case "pre" or "listing":
                        p.PopUntil(Scope.Button, "p");
                        p.AddElement();
                        // The newline, if any, will be dealt with by the TextToken case.
                        p._framesetOk = false;
                        break;
                    case "form":
                        if (p._form is not null && !p.OeContains("template")) return true; // ignore the token
                        p.PopUntil(Scope.Button, "p");
                        p.AddElement();
                        if (!p.OeContains("template")) p._form = p.TopNode();
                        break;
                    case "li":
                        p._framesetOk = false;
                        for (var i = p._oe.Count - 1; i >= 0; i--)
                        {
                            var node = p._oe[i];
                            if (node.Atom == "li") Truncate(p._oe, i);
                            else if (node.Atom is "address" or "div" or "p" || !IsSpecialElement(node)) continue;
                            break;
                        }
                        p.PopUntil(Scope.Button, "p");
                        p.AddElement();
                        break;
                    case "dd" or "dt":
                        p._framesetOk = false;
                        for (var i = p._oe.Count - 1; i >= 0; i--)
                        {
                            var node = p._oe[i];
                            if (node.Atom is "dd" or "dt") Truncate(p._oe, i);
                            else if (node.Atom is "address" or "div" or "p" || !IsSpecialElement(node)) continue;
                            break;
                        }
                        p.PopUntil(Scope.Button, "p");
                        p.AddElement();
                        break;
                    case "plaintext":
                        p.PopUntil(Scope.Button, "p");
                        p.AddElement();
                        break;
                    case "button":
                        if (p.ElementInScope(Scope.Default, "button"))
                        {
                            p.GenerateImpliedEndTags();
                            p.PopUntil(Scope.Default, "button");
                        }
                        p.ReconstructActiveFormattingElements();
                        p.AddElement();
                        p._framesetOk = false;
                        break;
                    case "a":
                        for (var i = p._afe.Count - 1; i >= 0 && p._afe[i].Type != HtmlNodeType.ScopeMarker; i--)
                        {
                            var n = p._afe[i];
                            if (n.Type == HtmlNodeType.Element && n.Atom == "a")
                            {
                                p.InBodyEndTagFormatting("a", "a");
                                Remove(p._oe, n);
                                Remove(p._afe, n);
                                break;
                            }
                        }
                        p.ReconstructActiveFormattingElements();
                        p.AddFormattingElement();
                        break;
                    case "b" or "big" or "code" or "em" or "font" or "i" or "s" or "small" or "strike" or "strong" or "tt" or "u":
                        p.ReconstructActiveFormattingElements();
                        p.AddFormattingElement();
                        break;
                    case "nobr":
                        p.ReconstructActiveFormattingElements();
                        if (p.ElementInScope(Scope.Default, "nobr"))
                        {
                            p.InBodyEndTagFormatting("nobr", "nobr");
                            p.ReconstructActiveFormattingElements();
                        }
                        p.AddFormattingElement();
                        break;
                    case "applet" or "marquee" or "object":
                        p.ReconstructActiveFormattingElements();
                        p.AddElement();
                        p._afe.Add(ScopeMarker);
                        p._framesetOk = false;
                        break;
                    case "table":
                        if (!p._quirks) p.PopUntil(Scope.Button, "p");
                        p.AddElement();
                        p._framesetOk = false;
                        p._im = InTableIM;
                        return true;
                    case "area" or "br" or "embed" or "img" or "keygen" or "wbr":
                        p.ReconstructActiveFormattingElements();
                        p.AddElement();
                        Pop(p._oe);
                        p.AcknowledgeSelfClosingTag();
                        p._framesetOk = false;
                        break;
                    case "input":
                        p.PopUntil(Scope.Default, "select");
                        p.ReconstructActiveFormattingElements();
                        p.AddElement();
                        Pop(p._oe);
                        p.AcknowledgeSelfClosingTag();
                        foreach (var t in p._tok.Attr)
                            if (t.Key == "type" && t.Val.Equals("hidden", StringComparison.OrdinalIgnoreCase)) return true; // skip setting framesetOK = false
                        p._framesetOk = false;
                        break;
                    case "param" or "source" or "track":
                        p.AddElement();
                        Pop(p._oe);
                        p.AcknowledgeSelfClosingTag();
                        break;
                    case "hr":
                        if (p.ElementInScope(Scope.Button, "p"))
                        {
                            p.GenerateImpliedEndTags("p");
                            p.PopUntil(Scope.Default, "p");
                        }
                        if (p.ElementInScope(Scope.Default, "select")) p.GenerateImpliedEndTags();
                        p.AddElement();
                        Pop(p._oe);
                        p.AcknowledgeSelfClosingTag();
                        p._framesetOk = false;
                        break;
                    case "image":
                        p._tok.Data = "img";
                        return false;
                    case "textarea":
                        p.AddElement();
                        p.SetOriginalIM();
                        p._framesetOk = false;
                        p._im = TextIM;
                        break;
                    case "xmp":
                        p.PopUntil(Scope.Button, "p");
                        p.ReconstructActiveFormattingElements();
                        p._framesetOk = false;
                        p.ParseGenericRawTextElement();
                        break;
                    case "iframe":
                        p._framesetOk = false;
                        p.ParseGenericRawTextElement();
                        break;
                    case "noembed":
                        p.ParseGenericRawTextElement();
                        break;
                    case "noscript":
                        if (p._scripting)
                        {
                            p.ParseGenericRawTextElement();
                            return true;
                        }
                        p.ReconstructActiveFormattingElements();
                        p.AddElement();
                        // Don't let the tokenizer go into raw text mode when scripting is disabled.
                        p._tokenizer.NextIsNotRawText();
                        break;
                    case "select":
                        if (p.PopUntil(Scope.Default, "select")) return true;
                        p.ReconstructActiveFormattingElements();
                        p.AddElement();
                        p._framesetOk = false;
                        return true;
                    case "option":
                        if (p.ElementInScope(Scope.Default, "select")) p.GenerateImpliedEndTags("optgroup");
                        else if (p.TopNode().Atom == "option") Pop(p._oe);
                        p.ReconstructActiveFormattingElements();
                        p.AddElement();
                        break;
                    case "optgroup":
                        if (p.ElementInScope(Scope.Default, "select")) p.GenerateImpliedEndTags();
                        else if (p.TopNode().Atom == "option") Pop(p._oe);
                        p.ReconstructActiveFormattingElements();
                        p.AddElement();
                        break;
                    case "rb" or "rtc":
                        if (p.ElementInScope(Scope.Default, "ruby")) p.GenerateImpliedEndTags();
                        p.AddElement();
                        break;
                    case "rp" or "rt":
                        if (p.ElementInScope(Scope.Default, "ruby")) p.GenerateImpliedEndTags("rtc");
                        p.AddElement();
                        break;
                    case "math" or "svg":
                        p.ReconstructActiveFormattingElements();
                        AdjustForeignAttributes(p._tok.Attr);
                        p.AddElement();
                        p.TopNode().Namespace = p._tok.Data;
                        if (p._hasSelfClosingToken)
                        {
                            Pop(p._oe);
                            p.AcknowledgeSelfClosingTag();
                        }
                        return true;
                    case "caption" or "col" or "colgroup" or "frame" or "head" or "tbody" or "td" or "tfoot" or "th" or "thead" or "tr":
                        break; // ignore the token
                    default:
                        p.ReconstructActiveFormattingElements();
                        p.AddElement();
                        break;
                }
                break;
            case HtmlTokenType.EndTag:
                switch (p._tok.Atom())
                {
                    case "body":
                        if (p.ElementInScope(Scope.Default, "body")) p._im = AfterBodyIM;
                        break;
                    case "html":
                        if (p.ElementInScope(Scope.Default, "body"))
                        {
                            p.ParseImpliedToken(HtmlTokenType.EndTag, "body");
                            return false;
                        }
                        return true;
                    case "address" or "article" or "aside" or "blockquote" or "button" or "center" or "details" or "dialog" or "dir" or "div"
                        or "dl" or "fieldset" or "figcaption" or "figure" or "footer" or "header" or "hgroup" or "listing" or "main" or "menu"
                        or "nav" or "ol" or "pre" or "search" or "section" or "select" or "summary" or "ul":
                    {
                        var atom = p._tok.Atom();
                        if (!p.ElementInScope(Scope.Default, atom)) return true; // ignore the token
                        p.GenerateImpliedEndTags();
                        p.PopUntil(Scope.Default, atom);
                        break;
                    }
                    case "form":
                        if (p.OeContains("template"))
                        {
                            var i = p.IndexOfElementInScope(Scope.Default, "form");
                            if (i == -1) return true; // ignore the token
                            p.GenerateImpliedEndTags();
                            if (p._oe[i].Atom != "form") return true; // ignore the token
                            p.PopUntil(Scope.Default, "form");
                        }
                        else
                        {
                            var node = p._form;
                            p._form = null;
                            var i = p.IndexOfElementInScope(Scope.Default, "form");
                            if (node is null || i == -1 || p._oe[i] != node) return true; // ignore the token
                            p.GenerateImpliedEndTags();
                            Remove(p._oe, node);
                        }
                        break;
                    case "p":
                        if (!p.ElementInScope(Scope.Button, "p")) p.ParseImpliedToken(HtmlTokenType.StartTag, "p");
                        p.PopUntil(Scope.Button, "p");
                        break;
                    case "li":
                        p.PopUntil(Scope.ListItem, "li");
                        break;
                    case "dd" or "dt":
                        p.PopUntil(Scope.Default, p._tok.Atom());
                        break;
                    case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                        p.PopUntil(Scope.Default, "h1", "h2", "h3", "h4", "h5", "h6");
                        break;
                    case "a" or "b" or "big" or "code" or "em" or "font" or "i" or "nobr" or "s" or "small" or "strike" or "strong" or "tt" or "u":
                        p.InBodyEndTagFormatting(p._tok.Atom(), p._tok.Data);
                        break;
                    case "applet" or "marquee" or "object":
                        if (p.PopUntil(Scope.Default, p._tok.Atom())) p.ClearActiveFormattingElements();
                        break;
                    case "br":
                        p._tok.Type = HtmlTokenType.StartTag;
                        return false;
                    case "template":
                        return InHeadIM(p);
                    default:
                        p.InBodyEndTagOther(p._tok.Atom(), p._tok.Data);
                        break;
                }
                break;
            case HtmlTokenType.Comment:
                p.AddComment();
                break;
            case HtmlTokenType.Error:
                // TODO in Go: remove this divergence from the HTML5 spec.
                if (p._templateStack.Count > 0)
                {
                    p._im = InTemplateIM;
                    return false;
                }
                // (Go then only checks the open elements to report a parse error.)
                break;
        }
        return true;
    }

    /// <summary>inBodyEndTagFormatting: the adoption agency algorithm.</summary>
    private void InBodyEndTagFormatting(string tagAtom, string tagName)
    {
        // This is the "adoption agency" algorithm, described at
        // https://html.spec.whatwg.org/multipage/syntax.html#adoptionAgency
        if (Top(_oe) is { } current && current.Data == tagName && IndexOf(_afe, current) == -1)
        {
            Pop(_oe);
            return;
        }
        for (var i = 0; i < 8; i++)
        {
            // Steps 5-6. Find the formatting element.
            HtmlNode? formattingElement = null;
            for (var j = _afe.Count - 1; j >= 0; j--)
            {
                if (_afe[j].Type == HtmlNodeType.ScopeMarker) break;
                if (_afe[j].Atom == tagAtom)
                {
                    formattingElement = _afe[j];
                    break;
                }
            }
            if (formattingElement is null)
            {
                InBodyEndTagOther(tagAtom, tagName);
                return;
            }
            // Step 7. Ignore the tag if formatting element is not in the stack of open elements.
            var feIndex = IndexOf(_oe, formattingElement);
            if (feIndex == -1)
            {
                Remove(_afe, formattingElement);
                return;
            }
            // Step 8. Ignore the tag if formatting element is not in the scope.
            if (!ElementInScope(Scope.Default, tagAtom)) return;

            // Steps 9-10. Find the furthest block.
            HtmlNode? furthestBlock = null;
            for (var k = feIndex; k < _oe.Count; k++)
            {
                if (IsSpecialElement(_oe[k]))
                {
                    furthestBlock = _oe[k];
                    break;
                }
            }
            if (furthestBlock is null)
            {
                var e = Pop(_oe);
                while (e != formattingElement) e = Pop(_oe);
                Remove(_afe, e);
                return;
            }

            // Steps 11-12. Find the common ancestor and bookmark node.
            var commonAncestor = _oe[feIndex - 1];
            var bookmark = IndexOf(_afe, formattingElement);

            // Step 13. The inner loop. Find the lastNode to reparent.
            var lastNode = furthestBlock;
            var node = furthestBlock;
            var x = IndexOf(_oe, node);
            // Step 13.1.
            var jj = 0;
            while (true)
            {
                // Step 13.2.
                jj++;
                // Step. 13.3.
                x--;
                node = _oe[x];
                // Step 13.4. Go to the next step if node is formatting element.
                if (node == formattingElement) break;
                // Step 13.5. Remove node from the list of active formatting elements if inner loop counter is greater than three and node is in the list of active formatting elements.
                var ni = IndexOf(_afe, node);
                if (jj > 3 && ni > -1)
                {
                    Remove(_afe, node);
                    // If any element of the list of active formatting elements is removed, we need to take care whether bookmark should be decremented or not.
                    if (ni <= bookmark) bookmark--;
                    continue;
                }
                // Step 13.6. Continue the next inner loop if node is not in the list of active formatting elements.
                if (IndexOf(_afe, node) == -1)
                {
                    Remove(_oe, node);
                    continue;
                }
                // Step 13.7.
                var clone = node.Clone();
                _afe[IndexOf(_afe, node)] = clone;
                _oe[IndexOf(_oe, node)] = clone;
                node = clone;
                // Step 13.8.
                if (lastNode == furthestBlock) bookmark = IndexOf(_afe, node) + 1;
                // Step 13.9.
                lastNode.Parent?.RemoveChild(lastNode);
                node.AppendChild(lastNode);
                // Step 13.10.
                lastNode = node;
            }

            // Step 14. Reparent lastNode to the common ancestor, or for misnested table nodes, to the foster parent.
            lastNode.Parent?.RemoveChild(lastNode);
            if (commonAncestor.Atom is "table" or "tbody" or "tfoot" or "thead" or "tr") FosterParent(lastNode);
            else commonAncestor.AppendChild(lastNode);

            // Steps 15-17. Reparent nodes from the furthest block's children to a clone of the formatting element.
            var feClone = formattingElement.Clone();
            while (furthestBlock.FirstChild is { } child)
            {
                furthestBlock.RemoveChild(child);
                feClone.AppendChild(child);
            }
            furthestBlock.AppendChild(feClone);

            // Step 18. Fix up the list of active formatting elements.
            var oldLoc = IndexOf(_afe, formattingElement);
            if (oldLoc != -1 && oldLoc < bookmark)
            {
                // Move the bookmark with the rest of the list.
                bookmark--;
            }
            Remove(_afe, formattingElement);
            _afe.Insert(bookmark, feClone);

            // Step 19. Fix up the stack of open elements.
            Remove(_oe, formattingElement);
            _oe.Insert(IndexOf(_oe, furthestBlock) + 1, feClone);
        }
    }

    /// <summary>inBodyEndTagOther: the "any other end tag" steps.</summary>
    private void InBodyEndTagOther(string tagAtom, string tagName)
    {
        for (var i = _oe.Count - 1; i >= 0; i--)
        {
            // Two element nodes have the same tag if they have the same Data and a nil Namespace.
            if (_oe[i].Namespace == "" && _oe[i].Atom == tagAtom && _oe[i].Data == tagName)
            {
                Truncate(_oe, i);
                break;
            }
            if (IsSpecialElement(_oe[i])) break;
        }
    }

    private static bool TextIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Error:
                Pop(p._oe);
                break;
            case HtmlTokenType.Text:
            {
                var d = p._tok.Data;
                if (Top(p._oe) is { Atom: "textarea", FirstChild: null })
                {
                    // Ignore a newline at the start of a <textarea> block.
                    if (d.Length > 0 && d[0] == '\r') d = d[1..];
                    if (d.Length > 0 && d[0] == '\n') d = d[1..];
                }
                if (d.Length == 0) return true;
                p.AddText(d);
                return true;
            }
            case HtmlTokenType.EndTag:
                Pop(p._oe);
                break;
        }
        p._im = p._originalIm!;
        p._originalIm = null;
        return p._tok.Type == HtmlTokenType.EndTag;
    }

    private static bool InTableIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Text:
                p._tok.Data = p._tok.Data.Replace("\0", "");
                if (Top(p._oe)!.Atom is "table" or "tbody" or "tfoot" or "thead" or "tr" && p._tok.Data.Trim(WhitespaceChars).Length == 0)
                {
                    p.AddText(p._tok.Data);
                    return true;
                }
                break;
            case HtmlTokenType.StartTag:
                switch (p._tok.Atom())
                {
                    case "caption":
                        p.ClearStackToContext(Scope.Table);
                        p._afe.Add(ScopeMarker);
                        p.AddElement();
                        p._im = InCaptionIM;
                        return true;
                    case "colgroup":
                        p.ClearStackToContext(Scope.Table);
                        p.AddElement();
                        p._im = InColumnGroupIM;
                        return true;
                    case "col":
                        p.ParseImpliedToken(HtmlTokenType.StartTag, "colgroup");
                        return false;
                    case "tbody" or "tfoot" or "thead":
                        p.ClearStackToContext(Scope.Table);
                        p.AddElement();
                        p._im = InTableBodyIM;
                        return true;
                    case "td" or "th" or "tr":
                        p.ParseImpliedToken(HtmlTokenType.StartTag, "tbody");
                        return false;
                    case "table":
                        if (p.PopUntil(Scope.Table, "table"))
                        {
                            p.ResetInsertionMode();
                            return false;
                        }
                        return true; // ignore the token
                    case "style" or "script" or "template":
                        return InHeadIM(p);
                    case "input":
                        foreach (var t in p._tok.Attr)
                        {
                            if (t.Key == "type" && t.Val.Equals("hidden", StringComparison.OrdinalIgnoreCase))
                            {
                                p.AddElement();
                                Pop(p._oe);
                                return true;
                            }
                        }
                        break; // otherwise drop down to the default action
                    case "form":
                        if (p.OeContains("template") || p._form is not null) return true; // ignore the token
                        p.AddElement();
                        p._form = Pop(p._oe);
                        break;
                }
                break;
            case HtmlTokenType.EndTag:
                switch (p._tok.Atom())
                {
                    case "table":
                        if (p.PopUntil(Scope.Table, "table"))
                        {
                            p.ResetInsertionMode();
                            return true;
                        }
                        return true; // ignore the token
                    case "body" or "caption" or "col" or "colgroup" or "html" or "tbody" or "td" or "tfoot" or "th" or "thead" or "tr":
                        return true; // ignore the token
                    case "template":
                        return InHeadIM(p);
                }
                break;
            case HtmlTokenType.Comment:
                p.AddComment();
                return true;
            case HtmlTokenType.Doctype:
                return true; // ignore the token
            case HtmlTokenType.Error:
                return InBodyIM(p);
        }
        p._fosterParenting = true;
        try { return InBodyIM(p); }
        finally { p._fosterParenting = false; }
    }

    private static bool InCaptionIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.StartTag:
                if (p._tok.Atom() is "caption" or "col" or "colgroup" or "tbody" or "td" or "tfoot" or "thead" or "tr")
                {
                    if (!p.PopUntil(Scope.Table, "caption")) return true; // ignore the token
                    p.ClearActiveFormattingElements();
                    p._im = InTableIM;
                    return false;
                }
                break;
            case HtmlTokenType.EndTag:
                switch (p._tok.Atom())
                {
                    case "caption":
                        if (p.PopUntil(Scope.Table, "caption"))
                        {
                            p.ClearActiveFormattingElements();
                            p._im = InTableIM;
                        }
                        return true;
                    case "table":
                        if (!p.PopUntil(Scope.Table, "caption")) return true; // ignore the token
                        p.ClearActiveFormattingElements();
                        p._im = InTableIM;
                        return false;
                    case "body" or "col" or "colgroup" or "html" or "tbody" or "td" or "tfoot" or "th" or "thead" or "tr":
                        return true; // ignore the token
                }
                break;
        }
        return InBodyIM(p);
    }

    private static bool InColumnGroupIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Text:
            {
                var s = TrimLeftWs(p._tok.Data);
                if (s.Length < p._tok.Data.Length)
                {
                    // Add the initial whitespace to the current node.
                    p.AddText(p._tok.Data[..(p._tok.Data.Length - s.Length)]);
                    if (s.Length == 0) return true;
                    p._tok.Data = s;
                }
                break;
            }
            case HtmlTokenType.Comment:
                p.AddComment();
                return true;
            case HtmlTokenType.Doctype:
                return true; // ignore the token
            case HtmlTokenType.StartTag:
                switch (p._tok.Atom())
                {
                    case "html":
                        return InBodyIM(p);
                    case "col":
                        p.AddElement();
                        Pop(p._oe);
                        p.AcknowledgeSelfClosingTag();
                        return true;
                    case "template":
                        return InHeadIM(p);
                }
                break;
            case HtmlTokenType.EndTag:
                switch (p._tok.Atom())
                {
                    case "colgroup":
                        if (Top(p._oe)!.Atom == "colgroup")
                        {
                            Pop(p._oe);
                            p._im = InTableIM;
                        }
                        return true;
                    case "col":
                        return true; // ignore the token
                    case "template":
                        return InHeadIM(p);
                }
                break;
            case HtmlTokenType.Error:
                return InBodyIM(p);
        }
        if (Top(p._oe)!.Atom != "colgroup") return true;
        Pop(p._oe);
        p._im = InTableIM;
        return false;
    }

    private static bool InTableBodyIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.StartTag:
                switch (p._tok.Atom())
                {
                    case "tr":
                        p.ClearStackToContext(Scope.TableBody);
                        p.AddElement();
                        p._im = InRowIM;
                        return true;
                    case "td" or "th":
                        p.ParseImpliedToken(HtmlTokenType.StartTag, "tr");
                        return false;
                    case "caption" or "col" or "colgroup" or "tbody" or "tfoot" or "thead":
                        if (p.PopUntil(Scope.Table, "tbody", "thead", "tfoot"))
                        {
                            p._im = InTableIM;
                            return false;
                        }
                        return true; // ignore the token
                }
                break;
            case HtmlTokenType.EndTag:
                switch (p._tok.Atom())
                {
                    case "tbody" or "tfoot" or "thead":
                        if (p.ElementInScope(Scope.Table, p._tok.Atom()))
                        {
                            p.ClearStackToContext(Scope.TableBody);
                            Pop(p._oe);
                            p._im = InTableIM;
                        }
                        return true;
                    case "table":
                        if (p.PopUntil(Scope.Table, "tbody", "thead", "tfoot"))
                        {
                            p._im = InTableIM;
                            return false;
                        }
                        return true; // ignore the token
                    case "body" or "caption" or "col" or "colgroup" or "html" or "td" or "th" or "tr":
                        return true; // ignore the token
                }
                break;
            case HtmlTokenType.Comment:
                p.AddComment();
                return true;
        }
        return InTableIM(p);
    }

    private static bool InRowIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.StartTag:
                switch (p._tok.Atom())
                {
                    case "td" or "th":
                        p.ClearStackToContext(Scope.TableRow);
                        p.AddElement();
                        p._afe.Add(ScopeMarker);
                        p._im = InCellIM;
                        return true;
                    case "caption" or "col" or "colgroup" or "tbody" or "tfoot" or "thead" or "tr":
                        if (p.ElementInScope(Scope.Table, "tr"))
                        {
                            p.ClearStackToContext(Scope.TableRow);
                            Pop(p._oe);
                            p._im = InTableBodyIM;
                            return false;
                        }
                        return true; // ignore the token
                }
                break;
            case HtmlTokenType.EndTag:
                switch (p._tok.Atom())
                {
                    case "tr":
                        if (p.ElementInScope(Scope.Table, "tr"))
                        {
                            p.ClearStackToContext(Scope.TableRow);
                            Pop(p._oe);
                            p._im = InTableBodyIM;
                            return true;
                        }
                        return true; // ignore the token
                    case "table":
                        if (p.ElementInScope(Scope.Table, "tr"))
                        {
                            p.ClearStackToContext(Scope.TableRow);
                            Pop(p._oe);
                            p._im = InTableBodyIM;
                            return false;
                        }
                        return true; // ignore the token
                    case "tbody" or "tfoot" or "thead":
                        if (p.ElementInScope(Scope.Table, p._tok.Atom()) && p.ElementInScope(Scope.Table, "tr"))
                        {
                            p.ClearStackToContext(Scope.TableRow);
                            Pop(p._oe);
                            p._im = InTableBodyIM;
                            return false;
                        }
                        return true; // ignore the token
                    case "body" or "caption" or "col" or "colgroup" or "html" or "td" or "th":
                        return true; // ignore the token
                }
                break;
        }
        return InTableIM(p);
    }

    private static bool InCellIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.StartTag:
                if (p._tok.Atom() is "caption" or "col" or "colgroup" or "tbody" or "td" or "tfoot" or "th" or "thead" or "tr")
                {
                    if (p.PopUntil(Scope.Table, "td", "th"))
                    {
                        // Close the cell and reprocess.
                        p.ClearActiveFormattingElements();
                        p._im = InRowIM;
                        return false;
                    }
                    // Ignore the token.
                    return true;
                }
                break;
            case HtmlTokenType.EndTag:
                switch (p._tok.Atom())
                {
                    case "td" or "th":
                        if (!p.PopUntil(Scope.Table, p._tok.Atom())) return true; // ignore the token
                        p.ClearActiveFormattingElements();
                        p._im = InRowIM;
                        return true;
                    case "body" or "caption" or "col" or "colgroup" or "html":
                        return true; // ignore the token
                    case "table" or "tbody" or "tfoot" or "thead" or "tr":
                        if (!p.ElementInScope(Scope.Table, p._tok.Atom())) return true; // ignore the token
                        // Close the cell and reprocess.
                        if (p.PopUntil(Scope.Table, "td", "th")) p.ClearActiveFormattingElements();
                        p._im = InRowIM;
                        return false;
                }
                break;
        }
        return InBodyIM(p);
    }

    private static bool InTemplateIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Text or HtmlTokenType.Comment or HtmlTokenType.Doctype:
                return InBodyIM(p);
            case HtmlTokenType.StartTag:
                switch (p._tok.Atom())
                {
                    case "base" or "basefont" or "bgsound" or "link" or "meta" or "noframes" or "script" or "style" or "template" or "title":
                        return InHeadIM(p);
                    case "caption" or "colgroup" or "tbody" or "tfoot" or "thead":
                        Pop(p._templateStack);
                        p._templateStack.Add(InTableIM);
                        p._im = InTableIM;
                        return false;
                    case "col":
                        Pop(p._templateStack);
                        p._templateStack.Add(InColumnGroupIM);
                        p._im = InColumnGroupIM;
                        return false;
                    case "tr":
                        Pop(p._templateStack);
                        p._templateStack.Add(InTableBodyIM);
                        p._im = InTableBodyIM;
                        return false;
                    case "td" or "th":
                        Pop(p._templateStack);
                        p._templateStack.Add(InRowIM);
                        p._im = InRowIM;
                        return false;
                    default:
                        Pop(p._templateStack);
                        p._templateStack.Add(InBodyIM);
                        p._im = InBodyIM;
                        return false;
                }
            case HtmlTokenType.EndTag:
                return p._tok.Atom() == "template" ? InHeadIM(p) : true; // otherwise ignore the token
            case HtmlTokenType.Error:
                if (!p.OeContains("template")) return true; // ignore the token
                // TODO in Go: remove this divergence from the HTML5 spec.
                p.GenerateImpliedEndTags();
                for (var i = p._oe.Count - 1; i >= 0; i--)
                {
                    if (p._oe[i] is { Namespace: "", Atom: "template" })
                    {
                        Truncate(p._oe, i);
                        break;
                    }
                }
                p.ClearActiveFormattingElements();
                Pop(p._templateStack);
                p.ResetInsertionMode();
                return false;
        }
        return false;
    }

    private static bool AfterBodyIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Error:
                return true; // stop parsing
            case HtmlTokenType.Text:
                if (TrimLeftWs(p._tok.Data).Length == 0) return InBodyIM(p); // it was all whitespace
                break;
            case HtmlTokenType.StartTag:
                if (p._tok.Atom() == "html") return InBodyIM(p);
                break;
            case HtmlTokenType.EndTag:
                if (p._tok.Atom() == "html")
                {
                    p._im = AfterAfterBodyIM;
                    return true;
                }
                break;
            case HtmlTokenType.Comment:
                // The comment is attached to the <html> element.
                if (p._oe.Count < 1 || p._oe[0].Atom != "html")
                    throw new HtmlParseException("html: bad parser state: <html> element not found, in the after-body insertion mode");
                p._oe[0].AppendChild(new HtmlNode { Type = HtmlNodeType.Comment, Data = p._tok.Data });
                return true;
        }
        p._im = InBodyIM;
        return false;
    }

    private static string KeepWhitespace(string s) => new([.. s.Where(c => c is ' ' or '\t' or '\n' or '\f' or '\r')]);

    private static bool InFramesetIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Comment:
                p.AddComment();
                break;
            case HtmlTokenType.Text:
            {
                // Ignore all text but whitespace.
                var s = KeepWhitespace(p._tok.Data);
                if (s.Length > 0) p.AddText(s);
                break;
            }
            case HtmlTokenType.StartTag:
                switch (p._tok.Atom())
                {
                    case "html":
                        return InBodyIM(p);
                    case "frameset":
                        p.AddElement();
                        break;
                    case "frame":
                        p.AddElement();
                        Pop(p._oe);
                        p.AcknowledgeSelfClosingTag();
                        break;
                    case "noframes":
                        return InHeadIM(p);
                }
                break;
            case HtmlTokenType.EndTag:
                if (p._tok.Atom() == "frameset" && Top(p._oe)!.Atom != "html")
                {
                    Pop(p._oe);
                    if (Top(p._oe)!.Atom != "frameset")
                    {
                        p._im = AfterFramesetIM;
                        return true;
                    }
                }
                break;
        }
        return true;
    }

    private static bool AfterFramesetIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Comment:
                p.AddComment();
                break;
            case HtmlTokenType.Text:
            {
                var s = KeepWhitespace(p._tok.Data);
                if (s.Length > 0) p.AddText(s);
                break;
            }
            case HtmlTokenType.StartTag:
                switch (p._tok.Atom())
                {
                    case "html":
                        return InBodyIM(p);
                    case "noframes":
                        return InHeadIM(p);
                }
                break;
            case HtmlTokenType.EndTag:
                if (p._tok.Atom() == "html")
                {
                    p._im = AfterAfterFramesetIM;
                    return true;
                }
                break;
        }
        return true;
    }

    private static bool AfterAfterBodyIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Error:
                return true; // stop parsing
            case HtmlTokenType.Text:
                if (TrimLeftWs(p._tok.Data).Length == 0) return InBodyIM(p); // it was all whitespace
                break;
            case HtmlTokenType.StartTag:
                if (p._tok.Atom() == "html") return InBodyIM(p);
                break;
            case HtmlTokenType.Comment:
                p._doc.AppendChild(new HtmlNode { Type = HtmlNodeType.Comment, Data = p._tok.Data });
                return true;
            case HtmlTokenType.Doctype:
                return InBodyIM(p);
        }
        p._im = InBodyIM;
        return false;
    }

    private static bool AfterAfterFramesetIM(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Comment:
                p._doc.AppendChild(new HtmlNode { Type = HtmlNodeType.Comment, Data = p._tok.Data });
                break;
            case HtmlTokenType.Text:
            {
                // Ignore all text but whitespace.
                var s = KeepWhitespace(p._tok.Data);
                if (s.Length > 0)
                {
                    p._tok.Data = s;
                    return InBodyIM(p);
                }
                break;
            }
            case HtmlTokenType.StartTag:
                switch (p._tok.Atom())
                {
                    case "html":
                        return InBodyIM(p);
                    case "noframes":
                        return InHeadIM(p);
                }
                break;
            case HtmlTokenType.Doctype:
                return InBodyIM(p);
        }
        return true;
    }

    private static bool IgnoreTheRemainingTokens(HtmlParser p) => true;

    // ---- foreign content ----

    private static readonly HashSet<string> Breakout =
    [
        "b", "big", "blockquote", "body", "br", "center", "code", "dd", "div", "dl", "dt", "em", "embed", "h1", "h2", "h3", "h4", "h5",
        "h6", "head", "hr", "i", "img", "li", "listing", "menu", "meta", "nobr", "ol", "p", "pre", "ruby", "s", "small", "span",
        "strong", "strike", "sub", "sup", "table", "tt", "u", "ul", "var",
    ];

    private static readonly Dictionary<string, string> SvgTagNameAdjustments = new()
    {
        ["altglyph"] = "altGlyph", ["altglyphdef"] = "altGlyphDef", ["altglyphitem"] = "altGlyphItem", ["animatecolor"] = "animateColor",
        ["animatemotion"] = "animateMotion", ["animatetransform"] = "animateTransform", ["clippath"] = "clipPath", ["feblend"] = "feBlend",
        ["fecolormatrix"] = "feColorMatrix", ["fecomponenttransfer"] = "feComponentTransfer", ["fecomposite"] = "feComposite",
        ["feconvolvematrix"] = "feConvolveMatrix", ["fediffuselighting"] = "feDiffuseLighting", ["fedisplacementmap"] = "feDisplacementMap",
        ["fedistantlight"] = "feDistantLight", ["feflood"] = "feFlood", ["fefunca"] = "feFuncA", ["fefuncb"] = "feFuncB",
        ["fefuncg"] = "feFuncG", ["fefuncr"] = "feFuncR", ["fegaussianblur"] = "feGaussianBlur", ["feimage"] = "feImage",
        ["femerge"] = "feMerge", ["femergenode"] = "feMergeNode", ["femorphology"] = "feMorphology", ["feoffset"] = "feOffset",
        ["fepointlight"] = "fePointLight", ["fespecularlighting"] = "feSpecularLighting", ["fespotlight"] = "feSpotLight",
        ["fetile"] = "feTile", ["feturbulence"] = "feTurbulence", ["foreignobject"] = "foreignObject", ["glyphref"] = "glyphRef",
        ["lineargradient"] = "linearGradient", ["radialgradient"] = "radialGradient", ["textpath"] = "textPath",
    };

    /// <summary>adjustForeignAttributes: xlink:, xml: and xmlns:xlink attributes get a namespace.</summary>
    private static void AdjustForeignAttributes(List<HtmlAttr> aa)
    {
        for (var i = 0; i < aa.Count; i++)
        {
            var key = aa[i].Key;
            if (key.Length == 0 || key[0] != 'x') continue;
            if (key is "xlink:actuate" or "xlink:arcrole" or "xlink:href" or "xlink:role" or "xlink:show" or "xlink:title" or "xlink:type"
                or "xml:lang" or "xml:space" or "xmlns:xlink")
            {
                var j = key.IndexOf(':');
                aa[i] = aa[i] with { Namespace = key[..j], Key = key[(j + 1)..] };
            }
        }
    }

    private static bool HtmlIntegrationPoint(HtmlNode n)
    {
        if (n.Type != HtmlNodeType.Element) return false;
        switch (n.Namespace)
        {
            case "math":
                if (n.Data == "annotation-xml")
                {
                    foreach (var a in n.Attr)
                    {
                        if (a.Key == "encoding"
                            && (a.Val.Equals("text/html", StringComparison.OrdinalIgnoreCase) || a.Val.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)))
                            return true;
                    }
                }
                break;
            case "svg":
                if (n.Data is "desc" or "foreignObject" or "title") return true;
                break;
        }
        return false;
    }

    private static bool MathMLTextIntegrationPoint(HtmlNode n) => n.Namespace == "math" && n.Data is "mi" or "mo" or "mn" or "ms" or "mtext";

    private static bool ParseForeignContent(HtmlParser p)
    {
        switch (p._tok.Type)
        {
            case HtmlTokenType.Text:
                if (p._framesetOk) p._framesetOk = p._tok.Data.TrimStart(" \t\r\n\f\0".ToCharArray()).Length == 0;
                p._tok.Data = p._tok.Data.Replace("\0", "�");
                p.AddText(p._tok.Data);
                break;
            case HtmlTokenType.Comment:
                p.AddComment();
                break;
            case HtmlTokenType.StartTag:
            {
                var b = Breakout.Contains(p._tok.Data);
                if (p._tok.Atom() == "font")
                {
                    foreach (var attr in p._tok.Attr)
                    {
                        if (attr.Key is "color" or "face" or "size")
                        {
                            b = true;
                            break;
                        }
                    }
                }
                if (b)
                {
                    for (var i = p._oe.Count - 1; i >= 0; i--)
                    {
                        var n = p._oe[i];
                        if (n.Namespace == "" || HtmlIntegrationPoint(n) || MathMLTextIntegrationPoint(n))
                        {
                            Truncate(p._oe, i + 1);
                            break;
                        }
                    }
                    return p._im(p);
                }
                var current = Top(p._oe)!;
                switch (current.Namespace)
                {
                    case "math":
                        break;
                    case "svg":
                        // Adjust SVG tag names. The tokenizer lower-cases tag names, but SVG wants e.g. "foreignObject" with a capital second "O".
                        if (SvgTagNameAdjustments.TryGetValue(p._tok.Data, out var x))
                        {
                            p._tok.Data = x;
                        }
                        break;
                    default:
                        throw new HtmlParseException("html: bad parser state: unexpected namespace");
                }
                AdjustForeignAttributes(p._tok.Attr);
                var ns = current.Namespace;
                p.AddElement();
                p.TopNode().Namespace = ns;
                if (ns != "")
                {
                    // Don't let the tokenizer go into raw text mode in foreign content (e.g. in an SVG <title> tag).
                    p._tokenizer.NextIsNotRawText();
                }
                if (p._hasSelfClosingToken)
                {
                    Pop(p._oe);
                    p.AcknowledgeSelfClosingTag();
                }
                break;
            }
            case HtmlTokenType.EndTag:
                if (p._oe[^1].Data.Equals(p._tok.Data, StringComparison.OrdinalIgnoreCase))
                {
                    Truncate(p._oe, p._oe.Count - 1);
                    return true;
                }
                for (var i = p._oe.Count - 1; i >= 0; i--)
                {
                    if (p._oe[i].Data.Equals(p._tok.Data, StringComparison.OrdinalIgnoreCase))
                    {
                        Truncate(p._oe, i);
                        return true;
                    }
                    if (i > 0 && p._oe[i - 1].Namespace == "") break;
                }
                return p._im(p);
        }
        return true;
    }

    private bool InForeignContent()
    {
        if (_oe.Count == 0) return false;
        var n = _oe[^1];
        if (n.Namespace == "") return false;
        if (MathMLTextIntegrationPoint(n))
        {
            if (_tok.Type == HtmlTokenType.StartTag && _tok.Atom() is not ("mglyph" or "malignmark")) return false;
            if (_tok.Type == HtmlTokenType.Text) return false;
        }
        if (n.Namespace == "math" && n.Atom == "annotation-xml" && _tok.Type == HtmlTokenType.StartTag && _tok.Atom() == "svg") return false;
        if (HtmlIntegrationPoint(n) && _tok.Type is HtmlTokenType.StartTag or HtmlTokenType.Text) return false;
        if (_tok.Type == HtmlTokenType.Error) return false;
        return true;
    }

    /// <summary>parseImpliedToken: parses a token as though it had appeared in the input.</summary>
    private void ParseImpliedToken(HtmlTokenType t, string tag)
    {
        var (realToken, selfClosing) = (_tok, _hasSelfClosingToken);
        _tok = new HtmlToken { Type = t, Data = tag };
        _hasSelfClosingToken = false;
        ParseCurrentToken();
        (_tok, _hasSelfClosingToken) = (realToken, selfClosing);
    }

    private void ParseCurrentToken()
    {
        if (_tok.Type == HtmlTokenType.SelfClosingTag)
        {
            _hasSelfClosingToken = true;
            _tok.Type = HtmlTokenType.StartTag;
        }
        var consumed = false;
        while (!consumed) consumed = InForeignContent() ? ParseForeignContent(this) : _im(this);
        // This is a parse error, but ignore it.
        _hasSelfClosingToken = false;
    }

    // ---- special elements and doctypes ----

    private static readonly HashSet<string> SpecialElements =
    [
        "address", "applet", "area", "article", "aside", "base", "basefont", "bgsound", "blockquote", "body", "br", "button", "caption",
        "center", "col", "colgroup", "dd", "details", "dir", "div", "dl", "dt", "embed", "fieldset", "figcaption", "figure", "footer",
        "form", "frame", "frameset", "h1", "h2", "h3", "h4", "h5", "h6", "head", "header", "hgroup", "hr", "html", "iframe", "img", "input",
        "keygen", "li", "link", "listing", "main", "marquee", "menu", "meta", "nav", "noembed", "noframes", "noscript", "object", "ol",
        "p", "param", "plaintext", "pre", "script", "section", "select", "source", "style", "summary", "table", "tbody", "td",
        "template", "textarea", "tfoot", "th", "thead", "title", "tr", "track", "ul", "wbr", "xmp",
    ];

    private static bool IsSpecialElement(HtmlNode element) => element.Namespace switch
    {
        "" or "html" => SpecialElements.Contains(element.Data),
        "math" => element.Data is "mi" or "mo" or "mn" or "ms" or "mtext" or "annotation-xml",
        "svg" => element.Data is "foreignObject" or "desc" or "title",
        _ => false,
    };

    private static readonly string[] QuirkyIds =
    [
        "+//silmaril//dtd html pro v0r11 19970101//", "-//advasoft ltd//dtd html 3.0 aswedit + extensions//",
        "-//as//dtd html 3.0 aswedit + extensions//", "-//ietf//dtd html 2.0 level 1//", "-//ietf//dtd html 2.0 level 2//",
        "-//ietf//dtd html 2.0 strict level 1//", "-//ietf//dtd html 2.0 strict level 2//", "-//ietf//dtd html 2.0 strict//",
        "-//ietf//dtd html 2.0//", "-//ietf//dtd html 2.1e//", "-//ietf//dtd html 3.0//", "-//ietf//dtd html 3.2 final//",
        "-//ietf//dtd html 3.2//", "-//ietf//dtd html 3//", "-//ietf//dtd html level 0//", "-//ietf//dtd html level 1//",
        "-//ietf//dtd html level 2//", "-//ietf//dtd html level 3//", "-//ietf//dtd html strict level 0//",
        "-//ietf//dtd html strict level 1//", "-//ietf//dtd html strict level 2//", "-//ietf//dtd html strict level 3//",
        "-//ietf//dtd html strict//", "-//ietf//dtd html//", "-//metrius//dtd metrius presentational//",
        "-//microsoft//dtd internet explorer 2.0 html strict//", "-//microsoft//dtd internet explorer 2.0 html//",
        "-//microsoft//dtd internet explorer 2.0 tables//", "-//microsoft//dtd internet explorer 3.0 html strict//",
        "-//microsoft//dtd internet explorer 3.0 html//", "-//microsoft//dtd internet explorer 3.0 tables//",
        "-//netscape comm. corp.//dtd html//", "-//netscape comm. corp.//dtd strict html//", "-//o'reilly and associates//dtd html 2.0//",
        "-//o'reilly and associates//dtd html extended 1.0//", "-//o'reilly and associates//dtd html extended relaxed 1.0//",
        "-//softquad software//dtd hotmetal pro 6.0::19990601::extensions to html 4.0//",
        "-//softquad//dtd hotmetal pro 4.0::19971010::extensions to html 4.0//", "-//spyglass//dtd html 2.0 extended//",
        "-//sq//dtd html 2.0 hotmetal + extensions//", "-//sun microsystems corp.//dtd hotjava html//",
        "-//sun microsystems corp.//dtd hotjava strict html//", "-//w3c//dtd html 3 1995-03-24//", "-//w3c//dtd html 3.2 draft//",
        "-//w3c//dtd html 3.2 final//", "-//w3c//dtd html 3.2//", "-//w3c//dtd html 3.2s draft//", "-//w3c//dtd html 4.0 frameset//",
        "-//w3c//dtd html 4.0 transitional//", "-//w3c//dtd html experimental 19960712//", "-//w3c//dtd html experimental 970421//",
        "-//w3c//dtd w3 html//", "-//w3o//dtd w3 html 3.0//", "-//webtechs//dtd mozilla html 2.0//", "-//webtechs//dtd mozilla html//",
    ];

    /// <summary>parseDoctype (doctype.go): the doctype node, and whether it puts the document in quirks mode.</summary>
    private static (HtmlNode, bool) ParseDoctype(string s)
    {
        var n = new HtmlNode { Type = HtmlNodeType.Doctype };
        var space = s.IndexOfAny(WhitespaceChars);
        if (space == -1) space = s.Length;
        n.Data = s[..space];
        // The comparison to "html" is case-sensitive.
        var quirks = n.Data != "html";
        n.Data = n.Data.ToLowerInvariant();
        s = s[space..].TrimStart(WhitespaceChars);
        if (s.Length < 6)
        {
            // It can't start with "PUBLIC" or "SYSTEM". Ignore the rest of the string.
            return (n, quirks || s.Length > 0);
        }
        var key = s[..6].ToLowerInvariant();
        s = s[6..];
        while (key is "public" or "system")
        {
            s = s.TrimStart(WhitespaceChars);
            if (s.Length == 0) break;
            var quote = s[0];
            if (quote != '"' && quote != '\'') break;
            s = s[1..];
            var q = s.IndexOf(quote);
            string id;
            if (q == -1)
            {
                id = s;
                s = "";
            }
            else
            {
                id = s[..q];
                s = s[(q + 1)..];
            }
            n.Attr.Add(new HtmlAttr("", key, id));
            key = key == "public" ? "system" : "";
        }
        if (key.Length > 0 || s.Length > 0) quirks = true;
        else if (n.Attr.Count > 0)
        {
            if (n.Attr[0].Key == "public")
            {
                var pub = n.Attr[0].Val.ToLowerInvariant();
                if (pub is "-//w3o//dtd w3 html strict 3.0//en//" or "-/w3d/dtd html 4.0 transitional/en" or "html") quirks = true;
                else if (QuirkyIds.Any(id => pub.StartsWith(id, StringComparison.Ordinal))) quirks = true;
                // The following two public IDs only cause quirks mode if there is no system ID.
                if (n.Attr.Count == 1 && (pub.StartsWith("-//w3c//dtd html 4.01 frameset//", StringComparison.Ordinal)
                    || pub.StartsWith("-//w3c//dtd html 4.01 transitional//", StringComparison.Ordinal)))
                    quirks = true;
            }
            var lastAttr = n.Attr[^1];
            if (lastAttr.Key == "system" && lastAttr.Val.Equals("http://www.ibm.com/data/dtd/v11/ibmxhtml1-transitional.dtd", StringComparison.OrdinalIgnoreCase))
                quirks = true;
        }
        return (n, quirks);
    }
}

/// <summary>
/// PocketBase's html2Text (tools/mailer/html2text.go): the plain-text part of an e-mail made from its HTML. Links
/// become "[text](href)", list items get "- ", indentation goes, and block elements and &lt;br&gt; start new lines.
/// </summary>
internal static class HtmlToText
{
    private static readonly HashSet<string> TagsToSkip =
        ["style", "script", "iframe", "applet", "object", "svg", "img", "button", "form", "textarea", "input", "select", "option", "template"];

    private static readonly HashSet<string> InlineTags = ["a", "span", "small", "strike", "strong", "sub", "sup", "em", "b", "u", "i"];

    /// <summary>The plain text, or "" where Go's parser fails (PocketBase then sends no plain part).</summary>
    public static string Convert(string html)
    {
        HtmlNode doc;
        try { doc = HtmlParser.Parse(Encoding.UTF8.GetBytes(html)); }
        catch (Exception ex) when (ex is HtmlParseException or NullReferenceException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            return ""; // Go recovers the parser's panic and returns it as an error
        }

        var builder = new StringBuilder();
        var canAddNewLine = false;
        Walk(doc, null);
        return builder.ToString().Trim();

        void Walk(HtmlNode n, StringBuilder? activeBuilder)
        {
            var isLink = n.Type == HtmlNodeType.Element && n.Data == "a";
            if (isLink) activeBuilder = new StringBuilder();
            else activeBuilder ??= builder;

            switch (n.Type)
            {
                case HtmlNodeType.Text:
                {
                    var txt = CollapseWhitespace(n.Data);
                    // The previous node has a new line, so it is safe to trim the indentation.
                    if (!canAddNewLine) txt = txt.TrimStart(' ');
                    if (txt.Length > 0)
                    {
                        activeBuilder.Append(txt);
                        canAddNewLine = true;
                    }
                    break;
                }
                case HtmlNodeType.Element:
                    if (n.Data == "br")
                    {
                        // Always write new lines when a <br> tag is used.
                        activeBuilder.Append("\r\n");
                        canAddNewLine = false;
                    }
                    else if (canAddNewLine && !InlineTags.Contains(n.Data))
                    {
                        activeBuilder.Append("\r\n");
                        canAddNewLine = false;
                    }
                    // Prefix list items with a dash.
                    if (n.Data == "li") activeBuilder.Append("- ");
                    break;
            }

            for (var c = n.FirstChild; c is not null; c = c.NextSibling)
                if (c.Type != HtmlNodeType.Element || !TagsToSkip.Contains(c.Data)) Walk(c, activeBuilder);

            // Format links as [label](href).
            if (isLink)
            {
                var linkTxt = activeBuilder.ToString().Trim();
                if (linkTxt.Length == 0) linkTxt = "LINK";
                builder.Append('[').Append(linkTxt).Append(']');
                foreach (var a in n.Attr)
                {
                    if (a.Key == "href")
                    {
                        if (a.Val.Length > 0) builder.Append('(').Append(a.Val).Append(')');
                        break;
                    }
                }
                activeBuilder.Clear();
            }
        }
    }

    /// <summary>Go's regexp \s+ (ASCII whitespace: \t \n \f \r and space) replaced by one space.</summary>
    private static string CollapseWhitespace(string s)
    {
        var b = new StringBuilder(s.Length);
        var inSpace = false;
        foreach (var c in s)
        {
            if (c is '\t' or '\n' or '\f' or '\r' or ' ')
            {
                if (!inSpace) b.Append(' ');
                inSpace = true;
            }
            else
            {
                b.Append(c);
                inSpace = false;
            }
        }
        return b.ToString();
    }
}
