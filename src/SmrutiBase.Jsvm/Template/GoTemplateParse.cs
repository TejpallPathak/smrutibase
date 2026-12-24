using System.Globalization;
using System.Text;

namespace SmrutiBase.Jsvm.Template;

// A port of Go 1.27's text/template/parse (lex.go, node.go, parse.go), which PocketBase's $template parses with.
// Positions are indexes into the C# string; error positions are turned into Go's byte columns where they are printed.

internal enum ItemType
{
    Error, Bool, Char, CharConstant, Comment, Complex, Assign, Declare, EOF, Field, Identifier, LeftDelim, LeftParen,
    Number, Pipe, RawString, RightDelim, RightParen, Space, String, Text, Variable,
    Keyword, Block, Break, Continue, Dot, Define, Else, End, If, Nil, Range, Template, With,
}

internal readonly record struct Item(ItemType Type, int Pos, string Val, int Line)
{
    public override string ToString()
    {
        if (Type == ItemType.EOF) return "EOF";
        if (Type == ItemType.Error) return Val;
        if (Type > ItemType.Keyword) return "<" + Val + ">";
        if (Encoding.UTF8.GetByteCount(Val) > 10) return GoQuote.Quote(GoQuote.TruncateRunes(Val, 10)) + "...";
        return GoQuote.Quote(Val);
    }
}

internal sealed class TemplateLexer
{
    internal delegate State? State(TemplateLexer l);

    const int Eof = -1;
    const string SpaceChars = " \t\r\n";
    const int TrimMarkerLen = 2;
    const string LeftComment = "/*";
    const string RightComment = "*/";

    static readonly Dictionary<string, ItemType> Keys = new()
    {
        ["."] = ItemType.Dot, ["block"] = ItemType.Block, ["break"] = ItemType.Break, ["continue"] = ItemType.Continue,
        ["define"] = ItemType.Define, ["else"] = ItemType.Else, ["end"] = ItemType.End, ["if"] = ItemType.If,
        ["range"] = ItemType.Range, ["nil"] = ItemType.Nil, ["template"] = ItemType.Template, ["with"] = ItemType.With,
    };

    string _input;
    readonly string _left, _right;
    int _pos, _start, _parenDepth, _line = 1, _startLine = 1;
    bool _atEof, _insideAction;
    Item _item;
    public bool EmitComment, BreakOk, ContinueOk;

    public TemplateLexer(string input, string left, string right)
    {
        _input = input;
        _left = left.Length == 0 ? "{{" : left;
        _right = right.Length == 0 ? "}}" : right;
    }

    int Next()
    {
        if (_pos >= _input.Length)
        {
            _atEof = true;
            return Eof;
        }
        var r = GoQuote.RuneAt(_input, _pos, out var w);
        _pos += w;
        if (r == '\n') _line++;
        return r;
    }

    int Peek()
    {
        var r = Next();
        Backup();
        return r;
    }

    void Backup()
    {
        if (_atEof || _pos <= 0) return;
        var w = _pos >= 2 && char.IsLowSurrogate(_input[_pos - 1]) && char.IsHighSurrogate(_input[_pos - 2]) ? 2 : 1;
        _pos -= w;
        if (_input[_pos] == '\n') _line--;
    }

    Item ThisItem(ItemType t)
    {
        var i = new Item(t, _start, _input[_start.._pos], _startLine);
        _start = _pos;
        _startLine = _line;
        return i;
    }

    State? Emit(ItemType t) => EmitItem(ThisItem(t));

    State? EmitItem(Item i)
    {
        _item = i;
        return null;
    }

    void Ignore()
    {
        _line += Count(_input, _start, _pos, '\n');
        _start = _pos;
        _startLine = _line;
    }

    bool Accept(string valid)
    {
        var r = Next();
        if (r is >= 0 and < 0x10000 && valid.Contains((char)r)) return true;
        Backup();
        return false;
    }

    void AcceptRun(string valid)
    {
        while (true)
        {
            var r = Next();
            if (r == Eof || r > 0xFFFF || !valid.Contains((char)r)) break;
        }
        Backup();
    }

    State? Errorf(string message)
    {
        _item = new Item(ItemType.Error, _start, message, _startLine);
        _start = 0;
        _pos = 0;
        _input = "";
        return null;
    }

    public Item NextItem()
    {
        _item = new Item(ItemType.EOF, _pos, "EOF", _startLine);
        State? state = _insideAction ? LexInsideAction : LexText;
        while (state is not null) state = state(this);
        return _item;
    }

    static int Count(string s, int from, int to, char c)
    {
        var n = 0;
        for (var i = from; i < to; i++)
            if (s[i] == c) n++;
        return n;
    }

    static bool IsSpace(int r) => r is ' ' or '\t' or '\r' or '\n';

    static bool IsAlphaNumeric(int r) => r == '_' || (r >= 0 && (Rune.IsLetter(new Rune(r)) || Rune.IsDigit(new Rune(r))));

    bool HasLeftTrimMarker(int at) => at + 1 < _input.Length && _input[at] == '-' && IsSpace(_input[at + 1]);

    bool HasRightTrimMarker(int at) => at >= 0 && at + 1 < _input.Length && IsSpace(_input[at]) && _input[at + 1] == '-';

    bool HasPrefix(int at, string prefix) => at >= 0 && at <= _input.Length && string.CompareOrdinal(_input, at, prefix, 0, prefix.Length) == 0 && at + prefix.Length <= _input.Length;

    static State? LexText(TemplateLexer l)
    {
        var x = l._input.IndexOf(l._left, l._pos, StringComparison.Ordinal);
        if (x >= 0)
        {
            if (x > l._pos)
            {
                l._pos = x;
                var trimLength = 0;
                var delimEnd = l._pos + l._left.Length;
                if (l.HasLeftTrimMarker(delimEnd)) trimLength = RightTrimLength(l._input, l._start, l._pos);
                l._pos -= trimLength;
                l._line += Count(l._input, l._start, l._pos, '\n');
                var i = l.ThisItem(ItemType.Text);
                l._pos += trimLength;
                l.Ignore();
                if (i.Val.Length > 0) return l.EmitItem(i);
            }
            return LexLeftDelim;
        }
        l._pos = l._input.Length;
        if (l._pos > l._start)
        {
            l._line += Count(l._input, l._start, l._pos, '\n');
            return l.Emit(ItemType.Text);
        }
        return l.Emit(ItemType.EOF);
    }

    static int RightTrimLength(string s, int from, int to)
    {
        var end = to;
        while (end > from && SpaceChars.Contains(s[end - 1])) end--;
        return to - end;
    }

    static int LeftTrimLength(string s, int from)
    {
        var i = from;
        while (i < s.Length && SpaceChars.Contains(s[i])) i++;
        return i - from;
    }

    (bool Delim, bool TrimSpaces) AtRightDelim()
    {
        if (HasRightTrimMarker(_pos) && HasPrefix(_pos + TrimMarkerLen, _right)) return (true, true);
        if (HasPrefix(_pos, _right)) return (true, false);
        return (false, false);
    }

    static State? LexLeftDelim(TemplateLexer l)
    {
        l._pos += l._left.Length;
        var trimSpace = l.HasLeftTrimMarker(l._pos);
        var afterMarker = trimSpace ? TrimMarkerLen : 0;
        if (l.HasPrefix(l._pos + afterMarker, LeftComment))
        {
            l._pos += afterMarker;
            l.Ignore();
            return LexComment;
        }
        var i = l.ThisItem(ItemType.LeftDelim);
        l._insideAction = true;
        l._pos += afterMarker;
        l.Ignore();
        l._parenDepth = 0;
        return l.EmitItem(i);
    }

    static State? LexComment(TemplateLexer l)
    {
        l._pos += LeftComment.Length;
        var x = l._input.IndexOf(RightComment, l._pos, StringComparison.Ordinal);
        if (x < 0) return l.Errorf("unclosed comment");
        l._pos = x + RightComment.Length;
        var (delim, trimSpace) = l.AtRightDelim();
        if (!delim) return l.Errorf("comment ends before closing delimiter");
        l._line += Count(l._input, l._start, l._pos, '\n');
        var i = l.ThisItem(ItemType.Comment);
        if (trimSpace) l._pos += TrimMarkerLen;
        l._pos += l._right.Length;
        if (trimSpace) l._pos += LeftTrimLength(l._input, l._pos);
        l.Ignore();
        if (l.EmitComment) return l.EmitItem(i);
        return LexText;
    }

    static State? LexRightDelim(TemplateLexer l)
    {
        var (_, trimSpace) = l.AtRightDelim();
        if (trimSpace)
        {
            l._pos += TrimMarkerLen;
            l.Ignore();
        }
        l._pos += l._right.Length;
        var i = l.ThisItem(ItemType.RightDelim);
        if (trimSpace)
        {
            l._pos += LeftTrimLength(l._input, l._pos);
            l.Ignore();
        }
        l._insideAction = false;
        return l.EmitItem(i);
    }

    static State? LexInsideAction(TemplateLexer l)
    {
        var (delim, _) = l.AtRightDelim();
        if (delim)
        {
            if (l._parenDepth == 0) return LexRightDelim;
            return l.Errorf("unclosed left paren");
        }
        var r = l.Next();
        switch (r)
        {
            case Eof:
                return l.Errorf("unclosed action");
            case ' ' or '\t' or '\r' or '\n':
                l.Backup();
                return LexSpace;
            case '=':
                return l.Emit(ItemType.Assign);
            case ':':
                if (l.Next() != '=') return l.Errorf("expected :=");
                return l.Emit(ItemType.Declare);
            case '|':
                return l.Emit(ItemType.Pipe);
            case '"':
                return LexQuote;
            case '`':
                return LexRawQuote;
            case '$':
                return LexVariable;
            case '\'':
                return LexChar;
            case '.':
                if (l._pos < l._input.Length)
                {
                    var c = l._input[l._pos];
                    if (c is < '0' or > '9') return LexField;
                }
                l.Backup();
                return LexNumber;
            case '+' or '-' or (>= '0' and <= '9'):
                l.Backup();
                return LexNumber;
            case '(':
                l._parenDepth++;
                return l.Emit(ItemType.LeftParen);
            case ')':
                l._parenDepth--;
                if (l._parenDepth < 0) return l.Errorf("unexpected right paren");
                return l.Emit(ItemType.RightParen);
        }
        if (IsAlphaNumeric(r))
        {
            l.Backup();
            return LexIdentifier;
        }
        if (r <= 0x7F && GoQuote.IsPrint(r)) return l.Emit(ItemType.Char);
        return l.Errorf("unrecognized character in action: " + GoQuote.SharpU(r));
    }

    static State? LexSpace(TemplateLexer l)
    {
        var numSpaces = 0;
        while (IsSpace(l.Peek()))
        {
            l.Next();
            numSpaces++;
        }
        if (l.HasRightTrimMarker(l._pos - 1) && l.HasPrefix(l._pos - 1 + TrimMarkerLen, l._right))
        {
            l.Backup();
            if (numSpaces == 1) return LexRightDelim;
        }
        return l.Emit(ItemType.Space);
    }

    static State? LexIdentifier(TemplateLexer l)
    {
        while (true)
        {
            var r = l.Next();
            if (IsAlphaNumeric(r)) continue;
            l.Backup();
            var word = l._input[l._start..l._pos];
            if (!l.AtTerminator()) return l.Errorf("bad character " + GoQuote.SharpU(r));
            if (Keys.TryGetValue(word, out var key) && key > ItemType.Keyword)
            {
                if (key == ItemType.Break && !l.BreakOk || key == ItemType.Continue && !l.ContinueOk) return l.Emit(ItemType.Identifier);
                return l.Emit(key);
            }
            if (word[0] == '.') return l.Emit(ItemType.Field);
            if (word is "true" or "false") return l.Emit(ItemType.Bool);
            return l.Emit(ItemType.Identifier);
        }
    }

    static State? LexField(TemplateLexer l) => LexFieldOrVariable(l, ItemType.Field);

    static State? LexVariable(TemplateLexer l)
    {
        if (l.AtTerminator()) return l.Emit(ItemType.Variable);
        return LexFieldOrVariable(l, ItemType.Variable);
    }

    static State? LexFieldOrVariable(TemplateLexer l, ItemType typ)
    {
        if (l.AtTerminator()) return l.Emit(typ == ItemType.Variable ? ItemType.Variable : ItemType.Dot);
        int r;
        while (true)
        {
            r = l.Next();
            if (!IsAlphaNumeric(r))
            {
                l.Backup();
                break;
            }
        }
        if (!l.AtTerminator()) return l.Errorf("bad character " + GoQuote.SharpU(r));
        return l.Emit(typ);
    }

    bool AtTerminator()
    {
        var r = Peek();
        if (IsSpace(r)) return true;
        if (r is Eof or '.' or ',' or '|' or ':' or ')' or '(') return true;
        return HasPrefix(_pos, _right);
    }

    static State? LexChar(TemplateLexer l)
    {
        while (true)
        {
            var r = l.Next();
            if (r == '\\')
            {
                var n = l.Next();
                if (n != Eof && n != '\n') continue;
                return l.Errorf("unterminated character constant");
            }
            if (r is Eof or '\n') return l.Errorf("unterminated character constant");
            if (r == '\'') break;
        }
        return l.Emit(ItemType.CharConstant);
    }

    static State? LexNumber(TemplateLexer l)
    {
        if (!l.ScanNumber()) return l.Errorf("bad number syntax: " + GoQuote.Quote(l._input[l._start..l._pos]));
        var sign = l.Peek();
        if (sign is '+' or '-')
        {
            if (!l.ScanNumber() || l._input[l._pos - 1] != 'i') return l.Errorf("bad number syntax: " + GoQuote.Quote(l._input[l._start..l._pos]));
            return l.Emit(ItemType.Complex);
        }
        return l.Emit(ItemType.Number);
    }

    bool ScanNumber()
    {
        Accept("+-");
        var digits = "0123456789_";
        if (Accept("0"))
        {
            if (Accept("xX")) digits = "0123456789abcdefABCDEF_";
            else if (Accept("oO")) digits = "01234567_";
            else if (Accept("bB")) digits = "01_";
        }
        AcceptRun(digits);
        if (Accept(".")) AcceptRun(digits);
        if (digits.Length == 10 + 1 && Accept("eE"))
        {
            Accept("+-");
            AcceptRun("0123456789_");
        }
        if (digits.Length == 16 + 6 + 1 && Accept("pP"))
        {
            Accept("+-");
            AcceptRun("0123456789_");
        }
        Accept("i");
        if (IsAlphaNumeric(Peek()))
        {
            Next();
            return false;
        }
        return true;
    }

    static State? LexQuote(TemplateLexer l)
    {
        while (true)
        {
            var r = l.Next();
            if (r == '\\')
            {
                var n = l.Next();
                if (n != Eof && n != '\n') continue;
                return l.Errorf("unterminated quoted string");
            }
            if (r is Eof or '\n') return l.Errorf("unterminated quoted string");
            if (r == '"') break;
        }
        return l.Emit(ItemType.String);
    }

    static State? LexRawQuote(TemplateLexer l)
    {
        while (true)
        {
            var r = l.Next();
            if (r == Eof) return l.Errorf("unterminated raw quoted string");
            if (r == '`') break;
        }
        return l.Emit(ItemType.RawString);
    }
}

internal enum NodeType
{
    Text, Action, Bool, Chain, Command, Dot, Else, End, Field, Identifier, If, List, Nil, Number, Pipe, Range, String,
    Template, Variable, With, Comment, Break, Continue,
}

internal abstract class Node(NodeType type, int pos, ParseTree? tree)
{
    public NodeType Type { get; } = type;
    public int Pos { get; set; } = pos;
    public ParseTree? Tree { get; set; } = tree;

    public override string ToString()
    {
        var sb = new StringBuilder();
        WriteTo(sb);
        return sb.ToString();
    }

    public abstract void WriteTo(StringBuilder sb);

    public abstract Node Copy();
}

internal sealed class ListNode(int pos, ParseTree? tree) : Node(NodeType.List, pos, tree)
{
    public List<Node> Nodes { get; } = [];

    public override void WriteTo(StringBuilder sb)
    {
        foreach (var n in Nodes) n.WriteTo(sb);
    }

    public ListNode CopyList()
    {
        var n = new ListNode(Pos, Tree);
        foreach (var e in Nodes) n.Nodes.Add(e.Copy());
        return n;
    }

    public override Node Copy() => CopyList();
}

internal sealed class TextNode(int pos, ParseTree? tree, string text) : Node(NodeType.Text, pos, tree)
{
    public string Text { get; set; } = text;

    public override void WriteTo(StringBuilder sb) => sb.Append(Text);

    public override Node Copy() => new TextNode(Pos, Tree, Text);
}

internal sealed class CommentNode(int pos, ParseTree? tree, string text) : Node(NodeType.Comment, pos, tree)
{
    public string Text { get; } = text;

    public override void WriteTo(StringBuilder sb) => sb.Append(Tree!.LeftDelim).Append(Text).Append(Tree.RightDelim);

    public override Node Copy() => new CommentNode(Pos, Tree, Text);
}

internal sealed class PipeNode(int pos, ParseTree? tree, int line, List<VariableNode>? decl) : Node(NodeType.Pipe, pos, tree)
{
    public int Line { get; } = line;
    public bool IsAssign { get; set; }
    public List<VariableNode> Decl { get; } = decl ?? [];
    public List<CommandNode> Cmds { get; set; } = [];

    public override void WriteTo(StringBuilder sb)
    {
        if (Decl.Count > 0)
        {
            for (var i = 0; i < Decl.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                Decl[i].WriteTo(sb);
            }
            sb.Append(IsAssign ? " = " : " := ");
        }
        for (var i = 0; i < Cmds.Count; i++)
        {
            if (i > 0) sb.Append(" | ");
            Cmds[i].WriteTo(sb);
        }
    }

    public PipeNode CopyPipe()
    {
        var n = new PipeNode(Pos, Tree, Line, Decl.Select(d => (VariableNode)d.Copy()).ToList()) { IsAssign = IsAssign };
        foreach (var c in Cmds) n.Cmds.Add((CommandNode)c.Copy());
        return n;
    }

    public override Node Copy() => CopyPipe();
}

internal sealed class ActionNode(int pos, ParseTree? tree, int line, PipeNode pipe) : Node(NodeType.Action, pos, tree)
{
    public int Line { get; } = line;
    public PipeNode Pipe { get; } = pipe;

    public override void WriteTo(StringBuilder sb)
    {
        sb.Append(Tree!.LeftDelim);
        Pipe.WriteTo(sb);
        sb.Append(Tree.RightDelim);
    }

    public override Node Copy() => new ActionNode(Pos, Tree, Line, Pipe.CopyPipe());
}

internal sealed class CommandNode(int pos, ParseTree? tree) : Node(NodeType.Command, pos, tree)
{
    public List<Node> Args { get; } = [];

    public override void WriteTo(StringBuilder sb)
    {
        for (var i = 0; i < Args.Count; i++)
        {
            if (i > 0) sb.Append(' ');
            if (Args[i] is PipeNode p)
            {
                sb.Append('(');
                p.WriteTo(sb);
                sb.Append(')');
                continue;
            }
            Args[i].WriteTo(sb);
        }
    }

    public override Node Copy()
    {
        var n = new CommandNode(Pos, Tree);
        foreach (var a in Args) n.Args.Add(a.Copy());
        return n;
    }
}

internal sealed class IdentifierNode(int pos, ParseTree? tree, string ident) : Node(NodeType.Identifier, pos, tree)
{
    public string Ident { get; } = ident;

    public override void WriteTo(StringBuilder sb) => sb.Append(Ident);

    public override Node Copy() => new IdentifierNode(Pos, Tree, Ident);
}

internal sealed class VariableNode(int pos, ParseTree? tree, string[] ident) : Node(NodeType.Variable, pos, tree)
{
    public string[] Ident { get; } = ident;

    public override void WriteTo(StringBuilder sb) => sb.AppendJoin('.', Ident);

    public override Node Copy() => new VariableNode(Pos, Tree, (string[])Ident.Clone());
}

internal sealed class DotNode(int pos, ParseTree? tree) : Node(NodeType.Dot, pos, tree)
{
    public override void WriteTo(StringBuilder sb) => sb.Append('.');

    public override Node Copy() => new DotNode(Pos, Tree);
}

internal sealed class NilNode(int pos, ParseTree? tree) : Node(NodeType.Nil, pos, tree)
{
    public override void WriteTo(StringBuilder sb) => sb.Append("nil");

    public override Node Copy() => new NilNode(Pos, Tree);
}

internal sealed class FieldNode(int pos, ParseTree? tree, string[] ident) : Node(NodeType.Field, pos, tree)
{
    public string[] Ident { get; } = ident;

    public override void WriteTo(StringBuilder sb)
    {
        foreach (var id in Ident) sb.Append('.').Append(id);
    }

    public override Node Copy() => new FieldNode(Pos, Tree, (string[])Ident.Clone());
}

internal sealed class ChainNode(int pos, ParseTree? tree, Node node) : Node(NodeType.Chain, pos, tree)
{
    public Node Node { get; } = node;
    public List<string> Field { get; } = [];

    public void Add(string field)
    {
        if (field.Length == 0 || field[0] != '.') throw new InvalidOperationException("no dot in field");
        field = field[1..];
        if (field.Length == 0) throw new InvalidOperationException("empty field");
        Field.Add(field);
    }

    public override void WriteTo(StringBuilder sb)
    {
        if (Node is PipeNode)
        {
            sb.Append('(');
            Node.WriteTo(sb);
            sb.Append(')');
        }
        else Node.WriteTo(sb);
        foreach (var f in Field) sb.Append('.').Append(f);
    }

    public override Node Copy()
    {
        var n = new ChainNode(Pos, Tree, Node);
        n.Field.AddRange(Field);
        return n;
    }
}

internal sealed class BoolNode(int pos, ParseTree? tree, bool value) : Node(NodeType.Bool, pos, tree)
{
    public bool True { get; } = value;

    public override void WriteTo(StringBuilder sb) => sb.Append(True ? "true" : "false");

    public override Node Copy() => new BoolNode(Pos, Tree, True);
}

internal sealed class NumberNode(int pos, ParseTree? tree, string text) : Node(NodeType.Number, pos, tree)
{
    public bool IsInt, IsUint, IsFloat, IsComplex;
    public long Int64;
    public ulong Uint64;
    public double Float64;
    public System.Numerics.Complex Complex128;
    public string Text { get; } = text;

    public override void WriteTo(StringBuilder sb) => sb.Append(Text);

    public override Node Copy() => (NumberNode)MemberwiseClone();

    public void SimplifyComplex()
    {
        IsFloat = Complex128.Imaginary == 0;
        if (!IsFloat) return;
        Float64 = Complex128.Real;
        IsInt = GoNumbers.FloatIsInt64(Float64, out Int64);
        IsUint = GoNumbers.FloatIsUint64(Float64, out Uint64);
    }
}

internal sealed class StringNode(int pos, ParseTree? tree, string quoted, string text) : Node(NodeType.String, pos, tree)
{
    public string Quoted { get; } = quoted;
    public string Text { get; } = text;

    public override void WriteTo(StringBuilder sb) => sb.Append(Quoted);

    public override Node Copy() => new StringNode(Pos, Tree, Quoted, Text);
}

internal sealed class EndNode(int pos, ParseTree? tree) : Node(NodeType.End, pos, tree)
{
    public override void WriteTo(StringBuilder sb) => sb.Append(Tree!.LeftDelim).Append("end").Append(Tree.RightDelim);

    public override Node Copy() => new EndNode(Pos, Tree);
}

internal sealed class ElseNode(int pos, ParseTree? tree, int line) : Node(NodeType.Else, pos, tree)
{
    public int Line { get; } = line;

    public override void WriteTo(StringBuilder sb) => sb.Append(Tree!.LeftDelim).Append("else").Append(Tree.RightDelim);

    public override Node Copy() => new ElseNode(Pos, Tree, Line);
}

internal sealed class BranchNode(NodeType type, int pos, ParseTree? tree, int line, PipeNode pipe, ListNode list, ListNode? elseList) : Node(type, pos, tree)
{
    public int Line { get; } = line;
    public PipeNode Pipe { get; } = pipe;
    public ListNode List { get; } = list;
    public ListNode? ElseList { get; } = elseList;

    public override void WriteTo(StringBuilder sb)
    {
        var name = Type switch { NodeType.If => "if", NodeType.Range => "range", NodeType.With => "with", _ => throw new InvalidOperationException("unknown branch type") };
        sb.Append(Tree!.LeftDelim).Append(name).Append(' ');
        Pipe.WriteTo(sb);
        sb.Append(Tree.RightDelim);
        List.WriteTo(sb);
        if (ElseList is not null)
        {
            sb.Append(Tree.LeftDelim).Append("else").Append(Tree.RightDelim);
            ElseList.WriteTo(sb);
        }
        sb.Append(Tree.LeftDelim).Append("end").Append(Tree.RightDelim);
    }

    public override Node Copy() => new BranchNode(Type, Pos, Tree, Line, Pipe.CopyPipe(), List.CopyList(), ElseList?.CopyList());
}

internal sealed class BreakNode(int pos, ParseTree? tree, int line) : Node(NodeType.Break, pos, tree)
{
    public int Line { get; } = line;

    public override void WriteTo(StringBuilder sb) => sb.Append(Tree!.LeftDelim).Append("break").Append(Tree.RightDelim);

    public override Node Copy() => new BreakNode(Pos, Tree, Line);
}

internal sealed class ContinueNode(int pos, ParseTree? tree, int line) : Node(NodeType.Continue, pos, tree)
{
    public int Line { get; } = line;

    public override void WriteTo(StringBuilder sb) => sb.Append(Tree!.LeftDelim).Append("continue").Append(Tree.RightDelim);

    public override Node Copy() => new ContinueNode(Pos, Tree, Line);
}

internal sealed class TemplateNode(int pos, ParseTree? tree, int line, string name, PipeNode? pipe) : Node(NodeType.Template, pos, tree)
{
    public int Line { get; } = line;
    public string Name { get; set; } = name;
    public PipeNode? Pipe { get; } = pipe;

    public override void WriteTo(StringBuilder sb)
    {
        sb.Append(Tree!.LeftDelim).Append("template ").Append(GoQuote.Quote(Name));
        if (Pipe is not null)
        {
            sb.Append(' ');
            Pipe.WriteTo(sb);
        }
        sb.Append(Tree.RightDelim);
    }

    public override Node Copy() => new TemplateNode(Pos, Tree, Line, Name, Pipe?.CopyPipe());
}

/// <summary>A template's parse error (Go's error from text/template/parse).</summary>
internal sealed class TemplateParseException(string message) : Exception(message);

/// <summary>parse.Tree: one template's parse tree and the parser that builds it.</summary>
internal sealed class ParseTree
{
    // Go allows 10,000 nested parentheses. Go's stack grows; here nested actions and parentheses also stop with Go's
    // error when the thread's stack runs low (JsVm.HasHostStackRoom), rather than overflowing it.
    const int MaxStackDepth = 10000;

    public string Name;
    public string ParseName = "";
    public ListNode? Root;
    public string Text = "";
    public string LeftDelim = "{{", RightDelim = "}}";

    List<IReadOnlyDictionary<string, object?>?> _funcs = [];
    TemplateLexer? _lex;
    readonly Item[] _token = new Item[3];
    int _peekCount;
    List<string> _vars = [];
    Dictionary<string, ParseTree>? _treeSet;
    int _actionLine, _rangeDepth, _stackDepth;

    public ParseTree(string name) => Name = name;

    public ParseTree Copy() => new(Name) { ParseName = ParseName, Root = Root?.CopyList(), Text = Text, LeftDelim = LeftDelim, RightDelim = RightDelim };

    /// <summary>parse.Parse: the trees of a template's text by name.</summary>
    public static Dictionary<string, ParseTree> Parse(string name, string text, string leftDelim, string rightDelim, params IReadOnlyDictionary<string, object?>?[] funcs)
    {
        var treeSet = new Dictionary<string, ParseTree>();
        var t = new ParseTree(name) { Text = text };
        t.ParseText(text, leftDelim, rightDelim, treeSet, funcs);
        return treeSet;
    }

    Item Next()
    {
        if (_peekCount > 0) _peekCount--;
        else _token[0] = _lex!.NextItem();
        return _token[_peekCount];
    }

    void Backup() => _peekCount++;

    void Backup2(Item t1)
    {
        _token[1] = t1;
        _peekCount = 2;
    }

    void Backup3(Item t2, Item t1)
    {
        _token[1] = t1;
        _token[2] = t2;
        _peekCount = 3;
    }

    Item Peek()
    {
        if (_peekCount > 0) return _token[_peekCount - 1];
        _peekCount = 1;
        _token[0] = _lex!.NextItem();
        return _token[0];
    }

    Item NextNonSpace()
    {
        Item token;
        do token = Next();
        while (token.Type == ItemType.Space);
        return token;
    }

    Item PeekNonSpace()
    {
        var token = NextNonSpace();
        Backup();
        return token;
    }

    /// <summary>Tree.ErrorContext: "name:line:column" (the column in bytes) and the node's text.</summary>
    public (string Location, string Context) ErrorContext(Node n)
    {
        var pos = n.Pos;
        var tree = n.Tree ?? this;
        var text = tree.Text[..Math.Min(pos, tree.Text.Length)];
        var nl = text.LastIndexOf('\n');
        var byteNum = nl == -1 ? Encoding.UTF8.GetByteCount(text) : Encoding.UTF8.GetByteCount(text.AsSpan(nl + 1));
        var lineNum = 1 + text.Count(c => c == '\n');
        return (tree.ParseName + ":" + lineNum.ToString(CultureInfo.InvariantCulture) + ":" + byteNum.ToString(CultureInfo.InvariantCulture), n.ToString());
    }

    TemplateParseException Errorf(string message)
    {
        Root = null;
        return new TemplateParseException("template: " + ParseName + ":" + _token[0].Line.ToString(CultureInfo.InvariantCulture) + ": " + message);
    }

    Item Expect(ItemType expected, string context)
    {
        var token = NextNonSpace();
        if (token.Type != expected) throw Unexpected(token, context);
        return token;
    }

    Item ExpectOneOf(ItemType expected1, ItemType expected2, string context)
    {
        var token = NextNonSpace();
        if (token.Type != expected1 && token.Type != expected2) throw Unexpected(token, context);
        return token;
    }

    TemplateParseException Unexpected(Item token, string context)
    {
        if (token.Type == ItemType.Error)
        {
            var extra = "";
            if (_actionLine != 0 && _actionLine != token.Line)
            {
                extra = " in action started at " + ParseName + ":" + _actionLine.ToString(CultureInfo.InvariantCulture);
                if (token.Val.EndsWith(" action", StringComparison.Ordinal)) extra = extra[" in action".Length..];
            }
            return Errorf(token + extra);
        }
        return Errorf("unexpected " + token + " in " + context);
    }

    void StartParse(List<IReadOnlyDictionary<string, object?>?> funcs, TemplateLexer lex, Dictionary<string, ParseTree> treeSet)
    {
        Root = null;
        _lex = lex;
        _vars = ["$"];
        _funcs = funcs;
        _treeSet = treeSet;
        _stackDepth = 0;
        lex.BreakOk = !HasFunction("break");
        lex.ContinueOk = !HasFunction("continue");
    }

    void StopParse()
    {
        _lex = null;
        _vars = [];
        _funcs = [];
        _treeSet = null;
    }

    public ParseTree ParseText(string text, string leftDelim, string rightDelim, Dictionary<string, ParseTree> treeSet, params IReadOnlyDictionary<string, object?>?[] funcs)
    {
        try
        {
            ParseName = Name;
            LeftDelim = leftDelim.Length == 0 ? "{{" : leftDelim;
            RightDelim = rightDelim.Length == 0 ? "}}" : rightDelim;
            var lexer = new TemplateLexer(text, LeftDelim, RightDelim);
            StartParse([.. funcs], lexer, treeSet);
            Text = text;
            ParseRoot();
            Add();
            StopParse();
            return this;
        }
        catch (TemplateParseException)
        {
            StopParse();
            throw;
        }
    }

    void Add()
    {
        if (!_treeSet!.TryGetValue(Name, out var tree) || IsEmptyTree(tree.Root))
        {
            _treeSet[Name] = this;
            return;
        }
        if (!IsEmptyTree(Root)) throw Errorf("template: multiple definition of template " + GoQuote.Quote(Name));
    }

    /// <summary>parse.IsEmptyTree.</summary>
    public static bool IsEmptyTree(Node? n)
    {
        switch (n)
        {
            case null: return true;
            case CommentNode: return true;
            case ListNode l:
                foreach (var node in l.Nodes)
                    if (!IsEmptyTree(node)) return false;
                return true;
            case TextNode t:
                foreach (var r in t.Text.EnumerateRunes())
                    if (!GoQuote.IsGoSpace(r.Value)) return false;
                return true;
            default: return false;
        }
    }

    void ParseRoot()
    {
        Root = new ListNode(Peek().Pos, this);
        while (Peek().Type != ItemType.EOF)
        {
            if (Peek().Type == ItemType.LeftDelim)
            {
                var delim = Next();
                if (NextNonSpace().Type == ItemType.Define)
                {
                    var newT = new ParseTree("definition") { Text = Text, LeftDelim = LeftDelim, RightDelim = RightDelim, ParseName = ParseName };
                    newT.StartParse(_funcs, _lex!, _treeSet!);
                    newT.ParseDefinition();
                    continue;
                }
                Backup2(delim);
            }
            var n = TextOrAction();
            if (n.Type is NodeType.End or NodeType.Else) throw Errorf("unexpected " + n);
            Root.Nodes.Add(n);
        }
    }

    void ParseDefinition()
    {
        const string context = "define clause";
        var name = ExpectOneOf(ItemType.String, ItemType.RawString, context);
        Name = GoQuote.Unquote(name.Val) ?? throw Errorf("invalid syntax");
        Expect(ItemType.RightDelim, context);
        var (list, end) = ItemList();
        Root = list;
        if (end.Type != NodeType.End) throw Errorf("unexpected " + end + " in " + context);
        Add();
        StopParse();
    }

    (ListNode List, Node Next) ItemList()
    {
        var list = new ListNode(PeekNonSpace().Pos, this);
        while (PeekNonSpace().Type != ItemType.EOF)
        {
            var n = TextOrAction();
            if (n.Type is NodeType.End or NodeType.Else) return (list, n);
            list.Nodes.Add(n);
        }
        throw Errorf("unexpected EOF");
    }

    Node TextOrAction()
    {
        var token = NextNonSpace();
        switch (token.Type)
        {
            case ItemType.Text:
                return new TextNode(token.Pos, this, token.Val);
            case ItemType.LeftDelim:
                _actionLine = token.Line;
                try
                {
                    return Action();
                }
                finally
                {
                    _actionLine = 0;
                }
            case ItemType.Comment:
                return new CommentNode(token.Pos, this, token.Val);
            default:
                throw Unexpected(token, "input");
        }
    }

    Node Action()
    {
        var token = NextNonSpace();
        switch (token.Type)
        {
            case ItemType.Block: return BlockControl();
            case ItemType.Break: return BreakControl(token.Pos, token.Line);
            case ItemType.Continue: return ContinueControl(token.Pos, token.Line);
            case ItemType.Else: return ElseControl();
            case ItemType.End: return EndControl();
            case ItemType.If: return BranchControl(NodeType.If, "if");
            case ItemType.Range: return BranchControl(NodeType.Range, "range");
            case ItemType.Template: return TemplateControl();
            case ItemType.With: return BranchControl(NodeType.With, "with");
        }
        Backup();
        var t = Peek();
        return new ActionNode(t.Pos, this, t.Line, Pipeline("command", ItemType.RightDelim));
    }

    Node BreakControl(int pos, int line)
    {
        var token = NextNonSpace();
        if (token.Type != ItemType.RightDelim) throw Unexpected(token, "{{break}}");
        if (_rangeDepth == 0) throw Errorf("{{break}} outside {{range}}");
        return new BreakNode(pos, this, line);
    }

    Node ContinueControl(int pos, int line)
    {
        var token = NextNonSpace();
        if (token.Type != ItemType.RightDelim) throw Unexpected(token, "{{continue}}");
        if (_rangeDepth == 0) throw Errorf("{{continue}} outside {{range}}");
        return new ContinueNode(pos, this, line);
    }

    PipeNode Pipeline(string context, ItemType end)
    {
        var token = PeekNonSpace();
        var pipe = new PipeNode(token.Pos, this, token.Line, null);
    decls:
        var v = PeekNonSpace();
        if (v.Type == ItemType.Variable)
        {
            Next();
            var tokenAfterVariable = Peek();
            var next = PeekNonSpace();
            if (next.Type is ItemType.Assign or ItemType.Declare)
            {
                pipe.IsAssign = next.Type == ItemType.Assign;
                NextNonSpace();
                pipe.Decl.Add(NewVariable(v.Pos, v.Val));
                _vars.Add(v.Val);
            }
            else if (next.Type == ItemType.Char && next.Val == ",")
            {
                NextNonSpace();
                pipe.Decl.Add(NewVariable(v.Pos, v.Val));
                _vars.Add(v.Val);
                if (context == "range" && pipe.Decl.Count < 2)
                {
                    switch (PeekNonSpace().Type)
                    {
                        case ItemType.Variable or ItemType.RightDelim or ItemType.RightParen:
                            goto decls;
                        default:
                            throw Errorf("range can only initialize variables");
                    }
                }
                throw Errorf("too many declarations in " + context);
            }
            else if (tokenAfterVariable.Type == ItemType.Space) Backup3(v, tokenAfterVariable);
            else Backup2(v);
        }
        while (true)
        {
            var t = NextNonSpace();
            if (t.Type == end)
            {
                CheckPipeline(pipe, context);
                return pipe;
            }
            switch (t.Type)
            {
                case ItemType.Bool or ItemType.CharConstant or ItemType.Complex or ItemType.Dot or ItemType.Field or ItemType.Identifier
                    or ItemType.Number or ItemType.Nil or ItemType.RawString or ItemType.String or ItemType.Variable or ItemType.LeftParen:
                    Backup();
                    pipe.Cmds.Add(Command());
                    break;
                default:
                    throw Unexpected(t, context);
            }
        }
    }

    void CheckPipeline(PipeNode pipe, string context)
    {
        if (pipe.Cmds.Count == 0) throw Errorf("missing value for " + context);
        for (var i = 1; i < pipe.Cmds.Count; i++)
            if (pipe.Cmds[i].Args[0].Type is NodeType.Bool or NodeType.Dot or NodeType.Nil or NodeType.Number or NodeType.String)
                throw Errorf("non executable command in pipeline stage " + (i + 1).ToString(CultureInfo.InvariantCulture));
    }

    Node BranchControl(NodeType type, string context)
    {
        if (!QuickJs.JsVm.HasHostStackRoom()) throw Errorf("max expression depth exceeded");
        var mark = _vars.Count;
        try
        {
            var pipe = Pipeline(context, ItemType.RightDelim);
            if (context == "range") _rangeDepth++;
            var (list, next) = ItemList();
            if (context == "range") _rangeDepth--;
            ListNode? elseList = null;
            if (next.Type == NodeType.Else)
            {
                if (context == "if" && Peek().Type == ItemType.If)
                {
                    Next();
                    elseList = new ListNode(next.Pos, this);
                    elseList.Nodes.Add(BranchControl(NodeType.If, "if"));
                }
                else if (context == "with" && Peek().Type == ItemType.With)
                {
                    Next();
                    elseList = new ListNode(next.Pos, this);
                    elseList.Nodes.Add(BranchControl(NodeType.With, "with"));
                }
                else
                {
                    (elseList, next) = ItemList();
                    if (next.Type != NodeType.End) throw Errorf("expected end; found " + next);
                }
            }
            return new BranchNode(type, pipe.Pos, this, pipe.Line, pipe, list, elseList);
        }
        finally
        {
            _vars.RemoveRange(mark, _vars.Count - mark);
        }
    }

    Node EndControl() => new EndNode(Expect(ItemType.RightDelim, "end").Pos, this);

    Node ElseControl()
    {
        var peek = PeekNonSpace();
        if (peek.Type is ItemType.If or ItemType.With) return new ElseNode(peek.Pos, this, peek.Line);
        var token = Expect(ItemType.RightDelim, "else");
        return new ElseNode(token.Pos, this, token.Line);
    }

    Node BlockControl()
    {
        const string context = "block clause";
        var token = NextNonSpace();
        var name = ParseTemplateName(token, context);
        var pipe = Pipeline(context, ItemType.RightDelim);
        var block = new ParseTree(name) { Text = Text, LeftDelim = LeftDelim, RightDelim = RightDelim, ParseName = ParseName };
        block.StartParse(_funcs, _lex!, _treeSet!);
        var (list, end) = block.ItemList();
        block.Root = list;
        if (end.Type != NodeType.End) throw Errorf("unexpected " + end + " in " + context);
        block.Add();
        block.StopParse();
        return new TemplateNode(token.Pos, this, token.Line, name, pipe);
    }

    Node TemplateControl()
    {
        const string context = "template clause";
        var token = NextNonSpace();
        var name = ParseTemplateName(token, context);
        PipeNode? pipe = null;
        if (NextNonSpace().Type != ItemType.RightDelim)
        {
            Backup();
            pipe = Pipeline(context, ItemType.RightDelim);
        }
        return new TemplateNode(token.Pos, this, token.Line, name, pipe);
    }

    string ParseTemplateName(Item token, string context)
    {
        if (token.Type is ItemType.String or ItemType.RawString) return GoQuote.Unquote(token.Val) ?? throw Errorf("invalid syntax");
        throw Unexpected(token, context);
    }

    CommandNode Command()
    {
        var cmd = new CommandNode(PeekNonSpace().Pos, this);
        while (true)
        {
            PeekNonSpace();
            var operand = Operand();
            if (operand is not null) cmd.Args.Add(operand);
            var token = Next();
            if (token.Type == ItemType.Space) continue;
            if (token.Type is ItemType.RightDelim or ItemType.RightParen) Backup();
            else if (token.Type != ItemType.Pipe) throw Unexpected(token, "operand");
            break;
        }
        if (cmd.Args.Count == 0) throw Errorf("empty command");
        return cmd;
    }

    Node? Operand()
    {
        var node = Term();
        if (node is null) return null;
        if (Peek().Type == ItemType.Field)
        {
            var chain = new ChainNode(Peek().Pos, this, node);
            while (Peek().Type == ItemType.Field) chain.Add(Next().Val);
            switch (node.Type)
            {
                case NodeType.Field:
                    node = new FieldNode(chain.Pos, this, chain.ToString()[1..].Split('.'));
                    break;
                case NodeType.Variable:
                    node = NewVariable(chain.Pos, chain.ToString());
                    break;
                case NodeType.Bool or NodeType.String or NodeType.Number or NodeType.Nil or NodeType.Dot:
                    throw Errorf("unexpected . after term " + GoQuote.Quote(node.ToString()));
                default:
                    node = chain;
                    break;
            }
        }
        return node;
    }

    Node? Term()
    {
        var token = NextNonSpace();
        switch (token.Type)
        {
            case ItemType.Identifier:
                if (!HasFunction(token.Val)) throw Errorf("function " + GoQuote.Quote(token.Val) + " not defined");
                return new IdentifierNode(token.Pos, this, token.Val);
            case ItemType.Dot:
                return new DotNode(token.Pos, this);
            case ItemType.Nil:
                return new NilNode(token.Pos, this);
            case ItemType.Variable:
                return UseVar(token.Pos, token.Val);
            case ItemType.Field:
                return new FieldNode(token.Pos, this, token.Val[1..].Split('.'));
            case ItemType.Bool:
                return new BoolNode(token.Pos, this, token.Val == "true");
            case ItemType.CharConstant or ItemType.Complex or ItemType.Number:
                return NewNumber(token.Pos, token.Val, token.Type);
            case ItemType.LeftParen:
                if (_stackDepth >= MaxStackDepth || !QuickJs.JsVm.HasHostStackRoom()) throw Errorf("max expression depth exceeded");
                _stackDepth++;
                try
                {
                    return Pipeline("parenthesized pipeline", ItemType.RightParen);
                }
                finally
                {
                    _stackDepth--;
                }
            case ItemType.String or ItemType.RawString:
                return new StringNode(token.Pos, this, token.Val, GoQuote.Unquote(token.Val) ?? throw Errorf("invalid syntax"));
        }
        Backup();
        return null;
    }

    bool HasFunction(string name)
    {
        foreach (var m in _funcs)
            if (m is not null && m.TryGetValue(name, out var f) && f is not null) return true;
        return false;
    }

    VariableNode NewVariable(int pos, string ident) => new(pos, this, ident.Split('.'));

    Node UseVar(int pos, string name)
    {
        var v = NewVariable(pos, name);
        if (_vars.Contains(v.Ident[0])) return v;
        throw Errorf("undefined variable " + GoQuote.Quote(v.Ident[0]));
    }

    NumberNode NewNumber(int pos, string text, ItemType typ)
    {
        var n = new NumberNode(pos, this, text);
        switch (typ)
        {
            case ItemType.CharConstant:
            {
                if (!GoQuote.UnquoteChar(text.AsSpan(1), text[0], out var rune, out _, out var tail)) throw Errorf("invalid syntax");
                if (tail != "'") throw Errorf("malformed character constant: " + text);
                n.Int64 = rune;
                n.IsInt = true;
                n.Uint64 = (ulong)rune;
                n.IsUint = true;
                n.Float64 = rune;
                n.IsFloat = true;
                return n;
            }
            case ItemType.Complex:
            {
                if (!GoNumbers.TryParseComplex(text, out n.Complex128)) throw Errorf("expected integer");
                n.IsComplex = true;
                n.SimplifyComplex();
                return n;
            }
        }
        if (text.Length > 0 && text[^1] == 'i' && GoNumbers.TryParseFloat(text[..^1], out var imag))
        {
            n.IsComplex = true;
            n.Complex128 = new System.Numerics.Complex(0, imag);
            n.SimplifyComplex();
            return n;
        }
        var uok = GoNumbers.TryParseUint(text, out var u);
        if (uok)
        {
            n.IsUint = true;
            n.Uint64 = u;
        }
        if (GoNumbers.TryParseInt(text, out var i))
        {
            n.IsInt = true;
            n.Int64 = i;
            if (i == 0)
            {
                n.IsUint = true;
                n.Uint64 = u;
            }
        }
        if (n.IsInt)
        {
            n.IsFloat = true;
            n.Float64 = n.Int64;
        }
        else if (n.IsUint)
        {
            n.IsFloat = true;
            n.Float64 = n.Uint64;
        }
        else if (GoNumbers.TryParseFloat(text, out var f))
        {
            if (text.IndexOfAny(['.', 'e', 'E', 'p', 'P']) < 0) throw Errorf("integer overflow: " + GoQuote.Quote(text));
            n.IsFloat = true;
            n.Float64 = f;
            if (!n.IsInt && GoNumbers.FloatIsInt64(f, out var fi))
            {
                n.IsInt = true;
                n.Int64 = fi;
            }
            if (!n.IsUint && GoNumbers.FloatIsUint64(f, out var fu))
            {
                n.IsUint = true;
                n.Uint64 = fu;
            }
        }
        if (!n.IsInt && !n.IsUint && !n.IsFloat) throw Errorf("illegal number syntax: " + GoQuote.Quote(text));
        return n;
    }
}
