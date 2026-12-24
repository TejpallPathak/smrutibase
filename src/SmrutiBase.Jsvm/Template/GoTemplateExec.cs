using System.Globalization;
using System.Text;

namespace SmrutiBase.Jsvm.Template;

/// <summary>A template's execution error (text/template's ExecError), with Go's text.</summary>
internal sealed class TemplateExecException(string message) : Exception(message);

/// <summary>The templates one text/template set shares (common): by name, with their funcs.</summary>
internal sealed class TextTemplateCommon
{
    public readonly Dictionary<string, TextTemplate> Tmpl = new(StringComparer.Ordinal);
    public readonly Dictionary<string, object?> ParseFuncs = new(StringComparer.Ordinal);
    public readonly Dictionary<string, GoFunc> ExecFuncs = new(StringComparer.Ordinal);
    public readonly object Lock = new();
}

/// <summary>text/template's Template (template.go, helper.go) over the ported parser.</summary>
internal sealed class TextTemplate
{
    public string Name { get; }
    public ParseTree? Tree { get; set; }
    public TextTemplateCommon? Common { get; private set; }
    string _leftDelim = "", _rightDelim = "";

    public TextTemplate(string name) => Name = name;

    public ListNode? Root => Tree?.Root;

    public static TextTemplate New(string name)
    {
        var t = new TextTemplate(name);
        t.Init();
        return t;
    }

    void Init() => Common ??= new TextTemplateCommon();

    public TextTemplate NewAssociated(string name)
    {
        Init();
        return new TextTemplate(name) { Common = Common, _leftDelim = _leftDelim, _rightDelim = _rightDelim };
    }

    public TextTemplate AddParseTree(string name, ParseTree tree)
    {
        Init();
        lock (Common!.Lock)
        {
            var nt = this;
            if (name != Name) nt = NewAssociated(name);
            if (Associate(nt, tree) || nt.Tree is null) nt.Tree = tree;
            return nt;
        }
    }

    bool Associate(TextTemplate nt, ParseTree tree)
    {
        if (Common!.Tmpl.TryGetValue(nt.Name, out var old) && ParseTree.IsEmptyTree(tree.Root) && old.Tree is not null) return false;
        Common.Tmpl[nt.Name] = nt;
        return true;
    }

    public List<TextTemplate> Templates()
    {
        if (Common is null) return [];
        lock (Common.Lock) return [.. Common.Tmpl.Values];
    }

    public TextTemplate Delims(string left, string right)
    {
        Init();
        _leftDelim = left;
        _rightDelim = right;
        return this;
    }

    /// <summary>Funcs: Go's addValueFuncs checks (a valid name, a func with 1 or 2 results) panic.</summary>
    public TextTemplate Funcs(IEnumerable<KeyValuePair<string, GoValue>> funcMap)
    {
        Init();
        lock (Common!.Lock)
        {
            foreach (var (name, fn) in funcMap)
            {
                if (!GoodName(name)) throw new TemplateFuncPanic("function name " + GoQuote.Quote(name) + " is not a valid identifier", isError: true);
                if (fn.Kind != GoKind.Func || fn.Data is not GoFunc f) throw new TemplateFuncPanic("value for " + name + " not a function", isError: false);
                if (GoodFunc(name, fn.Type!) is { } err) throw new TemplateFuncPanic(err, isError: true);
                Common.ExecFuncs[name] = f;
                Common.ParseFuncs[name] = f;
            }
        }
        return this;
    }

    public TextTemplate? Lookup(string name)
    {
        if (Common is null) return null;
        lock (Common.Lock) return Common.Tmpl.GetValueOrDefault(name);
    }

    /// <summary>Parse: the text's trees added to the set; a parse error throws TemplateParseException.</summary>
    public TextTemplate Parse(string text)
    {
        Init();
        Dictionary<string, object?> funcs;
        lock (Common!.Lock) funcs = new Dictionary<string, object?>(Common.ParseFuncs, StringComparer.Ordinal);
        var trees = ParseTree.Parse(Name, text, _leftDelim, _rightDelim, funcs, TemplateBuiltins.ParseNames);
        foreach (var (name, tree) in trees) AddParseTree(name, tree);
        return this;
    }

    /// <summary>DefinedTemplates: "; defined templates are: "a", "b"" (Go's map order; here the set's order).</summary>
    public string DefinedTemplates()
    {
        if (Common is null) return "";
        var sb = new StringBuilder();
        lock (Common.Lock)
        {
            foreach (var (name, tmpl) in Common.Tmpl)
            {
                if (tmpl.Tree?.Root is null) continue;
                sb.Append(sb.Length == 0 ? "; defined templates are: " : ", ").Append(GoQuote.Quote(name));
            }
        }
        return sb.ToString();
    }

    /// <summary>Execute into a string; an execution error throws TemplateExecException.</summary>
    public string Execute(GoValue data, IGoHostResolver? hosts)
    {
        var sb = new StringBuilder();
        Execute(data, hosts, sb);
        return sb.ToString();
    }

    /// <summary>Execute into a buffer, which keeps what was written before an error.</summary>
    public void Execute(GoValue data, IGoHostResolver? hosts, StringBuilder sb)
    {
        var state = new TemplateState(this, sb, hosts);
        state.Vars.Add(("$", data));
        var saved = TemplateBuiltins.CurrentHosts;
        TemplateBuiltins.CurrentHosts = hosts;
        try
        {
            if (Tree is null || Root is null) state.Errorf(GoQuote.Quote(Name) + " is an incomplete or empty template");
            state.Walk(data, Root!);
        }
        finally
        {
            TemplateBuiltins.CurrentHosts = saved;
        }
    }

    public GoFunc? FindExecFunc(string name)
    {
        if (Common is null) return null;
        lock (Common.Lock) return Common.ExecFuncs.GetValueOrDefault(name);
    }

    static bool GoodName(string name)
    {
        if (name.Length == 0) return false;
        var first = true;
        for (var i = 0; i < name.Length; i++)
        {
            var r = GoQuote.RuneAt(name, i, out var w);
            var s = char.ConvertFromUtf32(r);
            if (r == '_') { }
            else if (first && !char.IsLetter(s, 0)) return false;
            else if (!char.IsLetter(s, 0) && !char.IsDigit(s, 0)) return false;
            first = false;
            i += w - 1;
        }
        return true;
    }

    /// <summary>goodFunc: an error text, or null.</summary>
    public static string? GoodFunc(string name, GoTType typ) => typ.Out.Length switch
    {
        1 => null,
        2 when typ.Out[1] == GoTType.Error => null,
        2 => "invalid function signature for " + name + ": second return value should be error; is " + typ.Out[1].Name,
        _ => "function " + name + " has " + typ.Out.Length.ToString(CultureInfo.InvariantCulture) + " return values; should be 1 or 2",
    };
}

/// <summary>A panic of text/template's Funcs: a Go error value (isError) or a string, as Go panics with them.</summary>
internal sealed class TemplateFuncPanic(string message, bool isError) : Exception(message)
{
    public bool IsError { get; } = isError;
}

/// <summary>text/template's exec state (exec.go).</summary>
internal sealed class TemplateState(TextTemplate tmpl, StringBuilder wr, IGoHostResolver? hosts)
{
    const int MaxExecDepth = 100000;

    TextTemplate _tmpl = tmpl;
    Node? _node;
    public List<(string Name, GoValue Value)> Vars = [];
    int _depth;
    public IGoHostResolver? Hosts { get; } = hosts;

    sealed class BreakSignal : Exception;
    sealed class ContinueSignal : Exception;

    static readonly GoValue MissingVal = GoValue.Of(new GoTType("template.missingValType", GoKind.Struct), null);
    static bool IsMissing(GoValue v) => ReferenceEquals(v, MissingVal);

    void Push(string name, GoValue value) => Vars.Add((name, value));
    int Mark() => Vars.Count;
    void Pop(int mark) => Vars.RemoveRange(mark, Vars.Count - mark);

    void SetVar(string name, GoValue value)
    {
        for (var i = Vars.Count - 1; i >= 0; i--)
        {
            if (Vars[i].Name != name) continue;
            Vars[i] = (name, value);
            return;
        }
        Errorf("undefined variable: " + name);
    }

    void SetTopVar(int n, GoValue value) => Vars[^n] = (Vars[^n].Name, value);

    GoValue VarValue(string name)
    {
        for (var i = Vars.Count - 1; i >= 0; i--)
            if (Vars[i].Name == name) return Vars[i].Value;
        Errorf("undefined variable: " + name);
        return GoValue.Invalid;
    }

    void At(Node node) => _node = node;

    /// <summary>errorf: the message with the template, position and node.</summary>
    public void Errorf(string message)
    {
        var name = _tmpl.Name;
        if (_node is null) throw new TemplateExecException("template: " + name + ": " + message);
        var (location, context) = _tmpl.Tree!.ErrorContext(_node);
        throw new TemplateExecException("template: " + location + ": executing " + GoQuote.Quote(name) + " at <" + context + ">: " + message);
    }

    string V(GoValue v) => v.IsValid ? GoFmt.Sprintf("%v", [v], Hosts) : "<invalid reflect.Value>";

    static string T(GoTType? t) => t?.Name ?? "<nil>";

    public void Walk(GoValue dot, Node node)
    {
        At(node);
        switch (node)
        {
            case ActionNode a:
            {
                var val = EvalPipeline(dot, a.Pipe);
                if (a.Pipe.Decl.Count == 0) PrintValue(a, val);
                break;
            }
            case BreakNode: throw new BreakSignal();
            case CommentNode: break;
            case ContinueNode: throw new ContinueSignal();
            case BranchNode { Type: NodeType.If } b:
                WalkIfOrWith(NodeType.If, dot, b.Pipe, b.List, b.ElseList);
                break;
            case ListNode l:
                if (!QuickJs.JsVm.HasHostStackRoom()) Errorf("exceeded maximum template depth (" + MaxExecDepth.ToString(CultureInfo.InvariantCulture) + ")");
                foreach (var n in l.Nodes) Walk(dot, n);
                break;
            case BranchNode { Type: NodeType.Range } r:
                WalkRange(dot, r);
                break;
            case TemplateNode t:
                WalkTemplate(dot, t);
                break;
            case TextNode t:
                wr.Append(t.Text);
                break;
            case BranchNode { Type: NodeType.With } w:
                WalkIfOrWith(NodeType.With, dot, w.Pipe, w.List, w.ElseList);
                break;
            default:
                Errorf("unknown node: " + node);
                break;
        }
    }

    void WalkIfOrWith(NodeType typ, GoValue dot, PipeNode pipe, ListNode list, ListNode? elseList)
    {
        var mark = Mark();
        try
        {
            var val = EvalPipeline(dot, pipe);
            var (truth, ok) = IsTrue(IndirectInterface(val));
            if (!ok) Errorf("if/with can't use " + V(val));
            if (truth) Walk(typ == NodeType.With ? val : dot, list);
            else if (elseList is not null) Walk(dot, elseList);
        }
        finally
        {
            Pop(mark);
        }
    }

    public static (bool Truth, bool Ok) IsTrue(GoValue val)
    {
        if (!val.IsValid) return (false, true);
        switch (val.Kind)
        {
            case GoKind.Array or GoKind.Map or GoKind.Slice or GoKind.String: return (val.Len > 0, true);
            case GoKind.Bool: return (val.Bool, true);
            case GoKind.Complex64 or GoKind.Complex128: return (val.Complex != 0, true);
            case GoKind.Chan or GoKind.Func or GoKind.Pointer or GoKind.UnsafePointer or GoKind.Interface: return (!val.IsNil, true);
            case GoKind.Int or GoKind.Int8 or GoKind.Int16 or GoKind.Int32 or GoKind.Int64: return (val.Int != 0, true);
            case GoKind.Float32 or GoKind.Float64: return (val.Float != 0, true);
            case GoKind.Uint or GoKind.Uint8 or GoKind.Uint16 or GoKind.Uint32 or GoKind.Uint64 or GoKind.Uintptr: return (val.Uint != 0, true);
            case GoKind.Struct: return (true, true);
            default: return (false, false);
        }
    }

    void WalkRange(GoValue dot, BranchNode r)
    {
        At(r);
        var outer = Mark();
        try
        {
            var (val, _) = Indirect(EvalPipeline(dot, r.Pipe));
            var mark = Mark();
            void OneIteration(GoValue index, GoValue elem)
            {
                var decl = r.Pipe.Decl;
                if (decl.Count > 0)
                {
                    if (r.Pipe.IsAssign) SetVar(decl[0].Ident[0], decl.Count > 1 ? index : elem);
                    else SetTopVar(1, elem);
                }
                if (decl.Count > 1)
                {
                    if (r.Pipe.IsAssign) SetVar(decl[1].Ident[0], elem);
                    else SetTopVar(2, index);
                }
                try
                {
                    Walk(elem, r.List);
                }
                catch (ContinueSignal) { }
                finally
                {
                    Pop(mark);
                }
            }
            try
            {
                switch (val.Kind)
                {
                    case GoKind.Int or GoKind.Int8 or GoKind.Int16 or GoKind.Int32 or GoKind.Int64:
                    case GoKind.Uint or GoKind.Uint8 or GoKind.Uint16 or GoKind.Uint32 or GoKind.Uint64 or GoKind.Uintptr:
                    {
                        if (r.Pipe.Decl.Count > 1)
                        {
                            Errorf("can't use " + V(val) + " to iterate over more than one variable");
                            break;
                        }
                        var signed = val.Type!.IsInt;
                        var n = signed ? val.Int : (long)Math.Min(val.Uint, long.MaxValue);
                        if (n <= 0) break;
                        for (long i = 0; i < n; i++) OneIteration(GoValue.Invalid, signed ? GoValue.Of(val.Type, i) : GoValue.Of(val.Type, (ulong)i));
                        return;
                    }
                    case GoKind.Array or GoKind.Slice:
                        if (val.Len == 0) break;
                        for (var i = 0; i < val.Len; i++) OneIteration(GoValue.FromInt(i), val.Index(i));
                        return;
                    case GoKind.Map:
                        if (val.Len == 0) break;
                        foreach (var k in val.SortedKeys()) OneIteration(GoValue.Of(val.Type!.Key!, k), val.MapIndex(k));
                        return;
                    case GoKind.Invalid:
                        break;
                    default:
                        Errorf("range can't iterate over " + V(val));
                        break;
                }
            }
            catch (BreakSignal)
            {
                return;
            }
            if (r.ElseList is not null) Walk(dot, r.ElseList);
        }
        finally
        {
            Pop(outer);
        }
    }

    void WalkTemplate(GoValue dot, TemplateNode t)
    {
        At(t);
        var tmpl = _tmpl.Lookup(t.Name);
        if (tmpl is null) Errorf("template " + GoQuote.Quote(t.Name) + " not defined");
        if (_depth == MaxExecDepth || !QuickJs.JsVm.HasHostStackRoom()) Errorf("exceeded maximum template depth (" + MaxExecDepth.ToString(CultureInfo.InvariantCulture) + ")");
        dot = EvalPipeline(dot, t.Pipe);
        var saved = (_tmpl, Vars, _depth, _node);
        _depth++;
        _tmpl = tmpl!;
        Vars = [("$", dot)];
        try
        {
            Walk(dot, tmpl!.Root!);
        }
        finally
        {
            (_tmpl, Vars, _depth, _node) = saved;
        }
    }

    GoValue EvalPipeline(GoValue dot, PipeNode? pipe)
    {
        if (pipe is null) return GoValue.Invalid;
        At(pipe);
        var value = MissingVal;
        foreach (var cmd in pipe.Cmds)
        {
            value = EvalCommand(dot, cmd, value);
            if (value.Kind == GoKind.Interface && value.Type!.NumMethod == 0) value = value.Elem();
        }
        foreach (var variable in pipe.Decl)
        {
            if (pipe.IsAssign) SetVar(variable.Ident[0], value);
            else Push(variable.Ident[0], value);
        }
        return value;
    }

    void NotAFunction(List<Node> args, GoValue final)
    {
        if (args.Count > 1 || !IsMissing(final)) Errorf("can't give argument to non-function " + args[0]);
    }

    GoValue EvalCommand(GoValue dot, CommandNode cmd, GoValue final)
    {
        var firstWord = cmd.Args[0];
        switch (firstWord)
        {
            case FieldNode f: return EvalFieldNode(dot, f, cmd.Args, final);
            case ChainNode c: return EvalChainNode(dot, c, cmd.Args, final);
            case IdentifierNode i: return EvalFunction(dot, i, cmd, cmd.Args, final);
            case PipeNode p:
                NotAFunction(cmd.Args, final);
                return EvalPipeline(dot, p);
            case VariableNode v: return EvalVariableNode(dot, v, cmd.Args, final);
        }
        At(firstWord);
        NotAFunction(cmd.Args, final);
        switch (firstWord)
        {
            case BoolNode b: return GoValue.FromBool(b.True);
            case DotNode: return dot;
            case NilNode: Errorf("nil is not a command"); break;
            case NumberNode n: return IdealConstant(n);
            case StringNode s: return GoValue.FromString(s.Text);
        }
        Errorf("can't evaluate command " + GoQuote.Quote(firstWord.ToString()));
        return GoValue.Invalid;
    }

    GoValue IdealConstant(NumberNode constant)
    {
        At(constant);
        if (constant.IsComplex) return GoValue.Of(GoTType.Complex128, constant.Complex128);
        if (constant.IsFloat && !IsHexInt(constant.Text) && !IsRuneInt(constant.Text) && constant.Text.IndexOfAny(['.', 'e', 'E', 'p', 'P']) >= 0)
            return GoValue.Of(GoTType.Float64, constant.Float64);
        if (constant.IsInt) return GoValue.FromInt(constant.Int64);
        if (constant.IsUint) Errorf(constant.Text + " overflows int");
        return GoValue.Invalid;
    }

    static bool IsRuneInt(string s) => s.Length > 0 && s[0] == '\'';

    static bool IsHexInt(string s) => s.Length > 2 && s[0] == '0' && s[1] is 'x' or 'X' && s.IndexOfAny(['p', 'P']) < 0;

    GoValue EvalFieldNode(GoValue dot, FieldNode field, List<Node>? args, GoValue final)
    {
        At(field);
        return EvalFieldChain(dot, dot, field, field.Ident, args, final);
    }

    GoValue EvalChainNode(GoValue dot, ChainNode chain, List<Node>? args, GoValue final)
    {
        At(chain);
        if (chain.Field.Count == 0) Errorf("internal error: no fields in evalChainNode");
        if (chain.Node.Type == NodeType.Nil) Errorf("indirection through explicit nil in " + chain);
        var pipe = EvalArg(dot, null, chain.Node);
        return EvalFieldChain(dot, pipe, chain, [.. chain.Field], args, final);
    }

    GoValue EvalVariableNode(GoValue dot, VariableNode variable, List<Node>? args, GoValue final)
    {
        At(variable);
        var value = VarValue(variable.Ident[0]);
        if (variable.Ident.Length == 1)
        {
            if (args is not null) NotAFunction(args, final);
            return value;
        }
        return EvalFieldChain(dot, value, variable, variable.Ident[1..], args, final);
    }

    GoValue EvalFieldChain(GoValue dot, GoValue receiver, Node node, string[] ident, List<Node>? args, GoValue final)
    {
        var n = ident.Length;
        for (var i = 0; i < n - 1; i++) receiver = EvalField(dot, ident[i], node, null, MissingVal, receiver);
        return EvalField(dot, ident[n - 1], node, args, final, receiver);
    }

    GoValue EvalFunction(GoValue dot, IdentifierNode node, Node cmd, List<Node>? args, GoValue final)
    {
        At(node);
        var name = node.Ident;
        GoFunc? function = _tmpl.FindExecFunc(name);
        var isBuiltin = false;
        if (function is null && TemplateBuiltins.Funcs.TryGetValue(name, out var b))
        {
            function = b;
            isBuiltin = true;
        }
        if (function is null) Errorf(GoQuote.Quote(name) + " is not a defined function");
        return EvalCall(dot, function!, isBuiltin, cmd, name, args, final);
    }

    // Through pointers and interfaces; a host object is its own end (its fields and methods come from the binding).
    static (GoValue Value, bool IsNil) Indirect(GoValue v)
    {
        while (v.Kind == GoKind.Interface)
        {
            if (v.IsNil) return (v, true);
            v = v.Elem();
        }
        if (v.Kind == GoKind.Pointer && v.Data is null) return (v, true);
        return (v, false);
    }

    static GoValue IndirectInterface(GoValue v)
    {
        if (v.Kind != GoKind.Interface) return v;
        return v.IsNil ? GoValue.Invalid : v.Elem();
    }

    GoValue EvalField(GoValue dot, string fieldName, Node node, List<Node>? args, GoValue final, GoValue receiver)
    {
        if (!receiver.IsValid) return GoValue.Invalid;
        var typ = receiver.Type;
        (receiver, var isNil) = Indirect(receiver);
        if (receiver.Kind == GoKind.Interface && isNil)
        {
            Errorf("nil pointer evaluating " + T(typ) + "." + fieldName);
            return GoValue.Invalid;
        }
        var isHost = receiver.Kind is GoKind.Pointer or GoKind.Struct && receiver.Data is { } && receiver.Type != GoTType.ReflectValue;
        if (isHost && Hosts is not null && IsExportedName(fieldName) && Hosts.Method(receiver.Data!, fieldName) is { } method)
            return EvalCall(dot, method, false, node, fieldName, args, final);
        var hasArgs = args is { Count: > 1 } || !IsMissing(final);
        switch (receiver.Kind)
        {
            case GoKind.Struct or GoKind.Pointer when isHost:
                if (Hosts is not null && IsExportedName(fieldName) && Hosts.Field(receiver.Data!, fieldName, out var fieldValue))
                {
                    if (hasArgs) Errorf(fieldName + " has arguments but cannot be invoked as function");
                    return fieldValue;
                }
                break;
            case GoKind.Map:
                if (receiver.Type!.Key == GoTType.String)
                {
                    if (hasArgs) Errorf(fieldName + " is not a method but has arguments");
                    return receiver.MapIndex(fieldName);
                }
                break;
            case GoKind.Pointer:
                if (isNil) Errorf("nil pointer evaluating " + T(typ) + "." + fieldName);
                break;
        }
        Errorf("can't evaluate field " + fieldName + " in type " + T(typ));
        return GoValue.Invalid;
    }

    static bool IsExportedName(string name) => name.Length > 0 && char.IsUpper(name, 0);

    GoValue EvalCall(GoValue dot, GoFunc fun, bool isBuiltin, Node node, string name, List<Node>? args, GoValue final)
    {
        if (args is not null) args = args[1..];
        var typ = fun.Type;
        var argCount = args?.Count ?? 0;
        var numIn = argCount + (IsMissing(final) ? 0 : 1);
        var numFixed = argCount;
        if (typ.Variadic)
        {
            numFixed = typ.In.Length - 1;
            if (numIn < numFixed) Errorf("wrong number of args for " + name + ": want at least " + (typ.In.Length - 1).ToString(CultureInfo.InvariantCulture) + " got " + argCount.ToString(CultureInfo.InvariantCulture));
        }
        else if (numIn != typ.In.Length) Errorf("wrong number of args for " + name + ": want " + typ.In.Length.ToString(CultureInfo.InvariantCulture) + " got " + numIn.ToString(CultureInfo.InvariantCulture));
        if (TextTemplate.GoodFunc(name, typ) is { } bad) Errorf(bad);

        if (isBuiltin && name is "and" or "or")
        {
            var argType = typ.In[0];
            var v = GoValue.Invalid;
            foreach (var arg in args ?? [])
            {
                v = EvalArg(dot, argType, arg);
                if (Truth(v) == (name == "or")) return v;
            }
            if (!IsMissing(final)) v = ValidateType(final, argType);
            return v;
        }

        var argv = new GoValue[numIn];
        var i = 0;
        for (; i < numFixed && i < argCount; i++) argv[i] = EvalArg(dot, typ.In[i], args![i]);
        if (typ.Variadic)
        {
            var argType = typ.In[^1].Elem!;
            for (; i < argCount; i++) argv[i] = EvalArg(dot, argType, args![i]);
        }
        if (!IsMissing(final))
        {
            var t = typ.In[^1];
            if (typ.Variadic) t = numIn - 1 < numFixed ? typ.In[numIn - 1] : t.Elem!;
            argv[i] = ValidateType(final, t);
        }

        try
        {
            if (isBuiltin && name == "call")
            {
                var calleeName = argCount == 0 ? final.ToString() : args![0].ToString();
                if (argCount == 0 && final.Kind == GoKind.String) calleeName = final.Str;
                return TemplateBuiltins.Call(calleeName, argv[0], argv[1..], Hosts);
            }
            if (fun.Call is null) throw new GoCallError("reflect: call of a function that can't be called from a template");
            return fun.Call(argv);
        }
        catch (GoCallError e)
        {
            At(node);
            Errorf("error calling " + name + ": " + e.Message);
            return GoValue.Invalid;
        }
    }

    static bool CanBeNil(GoTType? typ) => typ is not null && (typ.Kind is GoKind.Chan or GoKind.Func or GoKind.Interface or GoKind.Map or GoKind.Pointer or GoKind.Slice || typ == GoTType.ReflectValue);

    GoValue ValidateType(GoValue value, GoTType? typ)
    {
        if (!value.IsValid)
        {
            if (typ is null) return GoValue.Invalid;
            if (typ == GoTType.ReflectValue) return GoValue.Invalid;
            if (CanBeNil(typ)) return GoValue.Of(typ, null);
            Errorf("invalid value; expected " + typ.Name);
        }
        if (typ == GoTType.ReflectValue) return value;
        if (typ is not null && !value.Type!.AssignableTo(typ))
        {
            if (value.Kind == GoKind.Interface && !value.IsNil)
            {
                value = value.Elem();
                if (value.Type!.AssignableTo(typ)) return value;
            }
            Errorf("wrong type for value; expected " + typ.Name + "; got " + value.Type!.Name);
        }
        return value;
    }

    GoValue EvalArg(GoValue dot, GoTType? typ, Node n)
    {
        At(n);
        switch (n)
        {
            case DotNode: return ValidateType(dot, typ);
            case NilNode:
                if (CanBeNil(typ)) return typ == GoTType.ReflectValue ? GoValue.Invalid : GoValue.Of(typ!, null);
                Errorf("cannot assign nil to " + T(typ));
                break;
            case FieldNode f: return ValidateType(EvalFieldNode(dot, f, [n], MissingVal), typ);
            case VariableNode v: return ValidateType(EvalVariableNode(dot, v, null, MissingVal), typ);
            case PipeNode p: return ValidateType(EvalPipeline(dot, p), typ);
            case IdentifierNode i: return ValidateType(EvalFunction(dot, i, i, null, MissingVal), typ);
            case ChainNode c: return ValidateType(EvalChainNode(dot, c, null, MissingVal), typ);
        }
        if (typ is null)
        {
            // a chain's node (typ nil in Go reaches typ.Kind() and panics; Go's own nodes never get here)
            return EvalEmptyInterface(dot, n);
        }
        switch (typ.Kind)
        {
            case GoKind.Bool:
                if (n is BoolNode b) return GoValue.Of(typ, b.True);
                Errorf("expected bool; found " + n);
                break;
            case GoKind.Complex64 or GoKind.Complex128:
                if (n is NumberNode { IsComplex: true } c) return GoValue.Of(typ, c.Complex128);
                Errorf("expected complex; found " + n);
                break;
            case GoKind.Float32 or GoKind.Float64:
                if (n is NumberNode { IsFloat: true } fl) return GoValue.Of(typ, fl.Float64);
                Errorf("expected float; found " + n);
                break;
            case GoKind.Int or GoKind.Int8 or GoKind.Int16 or GoKind.Int32 or GoKind.Int64:
                if (n is NumberNode { IsInt: true } ni) return GoValue.Of(typ, ni.Int64);
                Errorf("expected integer; found " + n);
                break;
            case GoKind.Interface when typ.NumMethod == 0:
                return EvalEmptyInterface(dot, n);
            case GoKind.Struct when typ == GoTType.ReflectValue:
                return EvalEmptyInterface(dot, n);
            case GoKind.String:
                if (n is StringNode s) return GoValue.Of(typ, s.Text);
                Errorf("expected string; found " + n);
                break;
            case GoKind.Uint or GoKind.Uint8 or GoKind.Uint16 or GoKind.Uint32 or GoKind.Uint64 or GoKind.Uintptr:
                if (n is NumberNode { IsUint: true } nu) return GoValue.Of(typ, nu.Uint64);
                Errorf("expected unsigned integer; found " + n);
                break;
        }
        Errorf("can't handle " + n + " for arg of type " + typ.Name);
        return GoValue.Invalid;
    }

    GoValue EvalEmptyInterface(GoValue dot, Node n)
    {
        At(n);
        switch (n)
        {
            case BoolNode b: return GoValue.FromBool(b.True);
            case DotNode: return dot;
            case FieldNode f: return EvalFieldNode(dot, f, null, MissingVal);
            case IdentifierNode i: return EvalFunction(dot, i, i, null, MissingVal);
            case NilNode: Errorf("evalEmptyInterface: nil (can't happen)"); break;
            case NumberNode num: return IdealConstant(num);
            case StringNode s: return GoValue.FromString(s.Text);
            case VariableNode v: return EvalVariableNode(dot, v, null, MissingVal);
            case PipeNode p: return EvalPipeline(dot, p);
        }
        Errorf("can't handle assignment of " + n + " to empty interface argument");
        return GoValue.Invalid;
    }

    public static bool Truth(GoValue arg) => IsTrue(IndirectInterface(arg)).Truth;

    void PrintValue(Node n, GoValue v)
    {
        At(n);
        if (!PrintableValue(v, out var iface)) Errorf("can't print " + n + " of type " + T(v.Type));
        wr.Append(GoFmt.Sprint([iface], Hosts));
    }

    /// <summary>printableValue: "&lt;no value&gt;" for an invalid value; false for a func or chan.</summary>
    public static bool PrintableValue(GoValue v, out GoValue printable)
    {
        if (v.Kind == GoKind.Pointer) (v, _) = Indirect(v);
        if (!v.IsValid)
        {
            printable = GoValue.FromString("<no value>");
            return true;
        }
        if (!v.Type!.IsError && !v.Type.IsStringer && v.Kind is GoKind.Chan or GoKind.Func)
        {
            printable = GoValue.Invalid;
            return false;
        }
        printable = v.Concrete();
        return true;
    }
}

/// <summary>text/template's builtin funcs (funcs.go) and its escapers.</summary>
internal static class TemplateBuiltins
{
    static readonly GoTType RV = GoTType.ReflectValue;
    static readonly GoTType RVs = new("[]reflect.Value", GoKind.Slice) { Elem = GoTType.ReflectValue };
    static readonly GoTType Anys = GoTType.SliceAny;

    public static readonly Dictionary<string, GoFunc> Funcs = new(StringComparer.Ordinal)
    {
        ["and"] = new(GoTType.Func([RV, RVs], [RV], true), null),
        ["call"] = new(GoTType.Func([RV, RVs], [RV], true), null),
        ["html"] = new(GoTType.Func([Anys], [GoTType.String], true), a => GoValue.FromString(HtmlEscapeString(EvalArgs(a, null)))),
        ["index"] = new(GoTType.Func([RV, RVs], [RV, GoTType.Error], true), a => Index(a[0], a[1..])),
        ["slice"] = new(GoTType.Func([RV, RVs], [RV, GoTType.Error], true), a => Slice(a[0], a[1..])),
        ["js"] = new(GoTType.Func([Anys], [GoTType.String], true), a => GoValue.FromString(JsEscapeString(EvalArgs(a, null)))),
        ["len"] = new(GoTType.Func([RV], [GoTType.Int, GoTType.Error], false), a => Length(a[0])),
        ["not"] = new(GoTType.Func([RV], [GoTType.Bool], false), a => GoValue.FromBool(!TemplateState.Truth(a[0]))),
        ["or"] = new(GoTType.Func([RV, RVs], [RV], true), null),
        ["print"] = new(GoTType.Func([Anys], [GoTType.String], true), a => GoValue.FromString(GoFmt.Sprint(Concrete(a), CurrentHosts))),
        ["printf"] = new(GoTType.Func([GoTType.String, Anys], [GoTType.String], true), a => GoValue.FromString(GoFmt.Sprintf(a[0].Str, Concrete(a[1..]), CurrentHosts))),
        ["println"] = new(GoTType.Func([Anys], [GoTType.String], true), a => GoValue.FromString(GoFmt.Sprintln(Concrete(a), CurrentHosts))),
        ["urlquery"] = new(GoTType.Func([Anys], [GoTType.String], true), a => GoValue.FromString(QueryEscape(EvalArgs(a, null)))),
        ["eq"] = new(GoTType.Func([RV, RVs], [GoTType.Bool, GoTType.Error], true), a => GoValue.FromBool(Eq(a[0], a[1..]))),
        ["ge"] = new(GoTType.Func([RV, RV], [GoTType.Bool, GoTType.Error], false), a => GoValue.FromBool(!Lt(a[0], a[1]))),
        ["gt"] = new(GoTType.Func([RV, RV], [GoTType.Bool, GoTType.Error], false), a => GoValue.FromBool(!Le(a[0], a[1]))),
        ["le"] = new(GoTType.Func([RV, RV], [GoTType.Bool, GoTType.Error], false), a => GoValue.FromBool(Le(a[0], a[1]))),
        ["lt"] = new(GoTType.Func([RV, RV], [GoTType.Bool, GoTType.Error], false), a => GoValue.FromBool(Lt(a[0], a[1]))),
        ["ne"] = new(GoTType.Func([RV, RV], [GoTType.Bool, GoTType.Error], false), a => GoValue.FromBool(!Eq(a[0], [a[1]]))),
    };

    /// <summary>The names the parser accepts as builtins.</summary>
    public static readonly IReadOnlyDictionary<string, object?> ParseNames = Funcs.ToDictionary(kv => kv.Key, kv => (object?)kv.Value, StringComparer.Ordinal);

    /// <summary>The running execution's host resolver, for the funcs that print values (Go's funcs take only their
    /// arguments; a template runs on one thread from start to end).</summary>
    [ThreadStatic] public static IGoHostResolver? CurrentHosts;

    static GoValue[] Concrete(GoValue[] a)
    {
        var r = new GoValue[a.Length];
        for (var i = 0; i < a.Length; i++) r[i] = a[i].Concrete();
        return r;
    }

    /// <summary>evalArgs: one string as is, else fmt.Sprint of the printable values.</summary>
    public static string EvalArgs(GoValue[] args, IGoHostResolver? hosts)
    {
        args = Concrete(args);
        if (args.Length == 1 && args[0].Type == GoTType.String) return args[0].Str;
        for (var i = 0; i < args.Length; i++)
            if (TemplateState.PrintableValue(args[i], out var p)) args[i] = p;
        return GoFmt.Sprint(args, hosts ?? CurrentHosts);
    }

    static GoValue IndirectInterface(GoValue v) => v.Kind != GoKind.Interface ? v : v.IsNil ? GoValue.Invalid : v.Elem();

    static bool IntLike(GoKind k) => k is GoKind.Int or GoKind.Int8 or GoKind.Int16 or GoKind.Int32 or GoKind.Int64 or GoKind.Uint or GoKind.Uint8 or GoKind.Uint16 or GoKind.Uint32 or GoKind.Uint64 or GoKind.Uintptr;

    static GoValue PrepareArg(GoValue value, GoTType argType)
    {
        if (!value.IsValid)
        {
            if (!(argType.Kind is GoKind.Chan or GoKind.Func or GoKind.Interface or GoKind.Map or GoKind.Pointer or GoKind.Slice || argType == GoTType.ReflectValue))
                throw new GoCallError("value is nil; should be of type " + argType.Name);
            return GoValue.Of(argType, null);
        }
        if (value.Type!.AssignableTo(argType)) return value;
        if (IntLike(value.Kind) && IntLike(argType.Kind))
            return argType.IsInt ? GoValue.Of(argType, value.Type.IsInt ? value.Int : (long)value.Uint) : GoValue.Of(argType, value.Type.IsInt ? (ulong)value.Int : value.Uint);
        throw new GoCallError("value has type " + value.Type.Name + "; should be " + argType.Name);
    }

    static int IndexArg(GoValue index, int cap)
    {
        long x;
        if (index.Type is { IsInt: true }) x = index.Int;
        else if (index.Type is { IsUint: true }) x = (long)index.Uint;
        else if (!index.IsValid) throw new GoCallError("cannot index slice/array with nil");
        else throw new GoCallError("cannot index slice/array with type " + index.Type!.Name);
        if (x < 0 || x > cap) throw new GoCallError("index out of range: " + x.ToString(CultureInfo.InvariantCulture));
        return (int)x;
    }

    static GoValue Index(GoValue item, GoValue[] indexes)
    {
        item = IndirectInterface(item);
        if (!item.IsValid) throw new GoCallError("index of untyped nil");
        foreach (var raw in indexes)
        {
            var index = IndirectInterface(raw);
            while (item.Kind == GoKind.Interface)
            {
                if (item.IsNil) throw new GoCallError("index of nil pointer");
                item = item.Elem();
            }
            if (item.Kind == GoKind.Pointer && item.Data is null) throw new GoCallError("index of nil pointer");
            switch (item.Kind)
            {
                case GoKind.Array or GoKind.Slice or GoKind.String:
                {
                    var x = IndexArg(index, item.Len);
                    // Go's Index panics on x == len; safeCall turns the panic into an error
                    if (x == item.Len) throw new GoCallError("reflect: " + (item.Kind == GoKind.String ? "string" : "slice") + " index out of range");
                    item = item.Index(x);
                    break;
                }
                case GoKind.Map:
                {
                    var key = PrepareArg(index, item.Type!.Key!);
                    item = item.MapIndex(key.Str) is { IsValid: true } x ? x : GoValue.Of(item.Type.Elem!, null);
                    break;
                }
                default:
                    throw new GoCallError("can't index item of type " + item.Type!.Name);
            }
        }
        return item;
    }

    static GoValue Slice(GoValue item, GoValue[] indexes)
    {
        item = IndirectInterface(item);
        if (!item.IsValid) throw new GoCallError("slice of untyped nil");
        while (item.Kind == GoKind.Interface)
        {
            if (item.IsNil) throw new GoCallError("slice of nil pointer");
            item = item.Elem();
        }
        if (indexes.Length > 3) throw new GoCallError("too many slice indexes: " + indexes.Length.ToString(CultureInfo.InvariantCulture));
        int cap;
        switch (item.Kind)
        {
            case GoKind.String:
                if (indexes.Length == 3) throw new GoCallError("cannot 3-index slice a string");
                cap = item.Len;
                break;
            case GoKind.Array or GoKind.Slice:
                cap = item.Len;
                break;
            default:
                throw new GoCallError("can't slice item of type " + item.Type!.Name);
        }
        int[] idx = [0, item.Len, 0];
        for (var i = 0; i < indexes.Length; i++) idx[i] = IndexArg(indexes[i], cap);
        if (idx[0] > idx[1]) throw new GoCallError("invalid slice index: " + idx[0] + " > " + idx[1]);
        if (indexes.Length == 3 && idx[1] > idx[2]) throw new GoCallError("invalid slice index: " + idx[1] + " > " + idx[2]);
        if (item.Kind == GoKind.String)
        {
            var bytes = Encoding.UTF8.GetBytes(item.Str);
            return GoValue.Of(item.Type!, Encoding.UTF8.GetString(bytes, idx[0], idx[1] - idx[0]));
        }
        var elems = new List<object?>();
        if (item.Data is ExportedSlice es)
        {
            for (var i = idx[0]; i < idx[1]; i++) elems.Add(es.Raw[i]);
            return GoValue.Of(item.Type!, new ExportedSlice(elems, CurrentHosts));
        }
        if (item.Data is byte[] b) return GoValue.Of(item.Type!, b[idx[0]..idx[1]]);
        return item;
    }

    static GoValue Length(GoValue item)
    {
        while (item.Kind == GoKind.Interface)
        {
            if (item.IsNil) throw new GoCallError("len of nil pointer");
            item = item.Elem();
        }
        if (!item.IsValid) throw new GoCallError("len of nil pointer");
        if (item.Kind == GoKind.Pointer && item.Data is null) throw new GoCallError("len of nil pointer");
        if (item.Kind is GoKind.Array or GoKind.Chan or GoKind.Map or GoKind.Slice or GoKind.String) return GoValue.FromInt(item.Len);
        throw new GoCallError("len of type " + item.Type!.Name);
    }

    /// <summary>call: fn with args, checked as Go's call does.</summary>
    public static GoValue Call(string name, GoValue fn, GoValue[] args, IGoHostResolver? hosts)
    {
        fn = IndirectInterface(fn);
        if (!fn.IsValid) throw new GoCallError("call of nil");
        var typ = fn.Type!;
        if (typ.Kind != GoKind.Func) throw new GoCallError("non-function " + name + " of type " + typ.Name);
        if (TextTemplate.GoodFunc(name, typ) is { } bad) throw new GoCallError(bad);
        var numIn = typ.In.Length;
        GoTType? dddType = null;
        if (typ.Variadic)
        {
            if (args.Length < numIn - 1) throw new GoCallError("wrong number of args for " + name + ": got " + args.Length + " want at least " + (numIn - 1));
            dddType = typ.In[numIn - 1].Elem;
        }
        else if (args.Length != numIn) throw new GoCallError("wrong number of args for " + name + ": got " + args.Length + " want " + numIn);
        var argv = new GoValue[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            var arg = IndirectInterface(args[i]);
            var argType = !typ.Variadic || i < numIn - 1 ? typ.In[i] : dddType!;
            try
            {
                argv[i] = PrepareArg(arg, argType);
            }
            catch (GoCallError e)
            {
                throw new GoCallError("arg " + i + ": " + e.Message);
            }
        }
        if (fn.Data is not GoFunc f || f.Call is null) throw new GoCallError("reflect: call of a function that can't be called from a template");
        return f.Call(argv);
    }

    enum BasicKind { Invalid, Bool, Complex, Int, Float, String, Uint }

    static BasicKind Basic(GoValue v) => v.Kind switch
    {
        GoKind.Bool => BasicKind.Bool,
        GoKind.Int or GoKind.Int8 or GoKind.Int16 or GoKind.Int32 or GoKind.Int64 => BasicKind.Int,
        GoKind.Uint or GoKind.Uint8 or GoKind.Uint16 or GoKind.Uint32 or GoKind.Uint64 or GoKind.Uintptr => BasicKind.Uint,
        GoKind.Float32 or GoKind.Float64 => BasicKind.Float,
        GoKind.Complex64 or GoKind.Complex128 => BasicKind.Complex,
        GoKind.String => BasicKind.String,
        _ => BasicKind.Invalid,
    };

    static bool IsNilValue(GoValue v) => !v.IsValid || v.Kind is GoKind.Chan or GoKind.Func or GoKind.Interface or GoKind.Map or GoKind.Pointer or GoKind.Slice && v.Data is null;

    static string V(GoValue v) => v.IsValid ? GoFmt.Sprintf("%v", [v], CurrentHosts) : "<invalid reflect.Value>";
    static string S(GoValue v) => v.IsValid ? GoFmt.Sprintf("%s", [v], CurrentHosts) : "<invalid reflect.Value>";

    static bool Eq(GoValue arg1, GoValue[] arg2)
    {
        arg1 = IndirectInterface(arg1);
        if (arg2.Length == 0) throw new GoCallError("missing argument for comparison");
        var k1 = Basic(arg1);
        foreach (var raw in arg2)
        {
            var arg = IndirectInterface(raw);
            var k2 = Basic(arg);
            var truth = false;
            if (k1 != k2)
            {
                if (k1 == BasicKind.Int && k2 == BasicKind.Uint) truth = arg1.Int >= 0 && (ulong)arg1.Int == arg.Uint;
                else if (k1 == BasicKind.Uint && k2 == BasicKind.Int) truth = arg.Int >= 0 && arg1.Uint == (ulong)arg.Int;
                else if (arg1.IsValid && arg.IsValid) throw new GoCallError("incompatible types for comparison: " + arg1.Type!.Name + " and " + arg.Type!.Name);
            }
            else
            {
                switch (k1)
                {
                    case BasicKind.Bool: truth = arg1.Bool == arg.Bool; break;
                    case BasicKind.Complex: truth = arg1.Complex == arg.Complex; break;
                    case BasicKind.Float: truth = arg1.Float == arg.Float; break;
                    case BasicKind.Int: truth = arg1.Int == arg.Int; break;
                    case BasicKind.String: truth = arg1.Str == arg.Str; break;
                    case BasicKind.Uint: truth = arg1.Uint == arg.Uint; break;
                    default:
                        if (!(arg1.Kind == arg.Kind || !arg1.IsValid || !arg.IsValid))
                            throw new GoCallError("non-comparable types " + S(arg1) + ": " + arg1.Type!.Name + ", " + arg.Type!.Name + ": " + V(arg));
                        if (IsNilValue(arg1) || IsNilValue(arg)) truth = IsNilValue(arg) == IsNilValue(arg1);
                        else
                        {
                            if (!arg.Type!.Comparable) throw new GoCallError("non-comparable type " + S(arg) + ": " + arg.Type.Name);
                            truth = arg1.Type == arg.Type && Equals(arg1.Data, arg.Data);
                        }
                        break;
                }
            }
            if (truth) return true;
        }
        return false;
    }

    static bool Lt(GoValue arg1, GoValue arg2)
    {
        arg1 = IndirectInterface(arg1);
        var k1 = Basic(arg1);
        if (k1 == BasicKind.Invalid) throw new GoCallError("invalid type for comparison");
        arg2 = IndirectInterface(arg2);
        var k2 = Basic(arg2);
        if (k2 == BasicKind.Invalid) throw new GoCallError("invalid type for comparison");
        if (k1 != k2)
        {
            if (k1 == BasicKind.Int && k2 == BasicKind.Uint) return arg1.Int < 0 || (ulong)arg1.Int < arg2.Uint;
            if (k1 == BasicKind.Uint && k2 == BasicKind.Int) return arg2.Int >= 0 && arg1.Uint < (ulong)arg2.Int;
            throw new GoCallError("incompatible types for comparison: " + arg1.Type!.Name + " and " + arg2.Type!.Name);
        }
        return k1 switch
        {
            BasicKind.Bool or BasicKind.Complex => throw new GoCallError("invalid type for comparison"),
            BasicKind.Float => arg1.Float < arg2.Float,
            BasicKind.Int => arg1.Int < arg2.Int,
            BasicKind.String => GoValue.CompareStrings(arg1.Str, arg2.Str) < 0,
            _ => arg1.Uint < arg2.Uint,
        };
    }

    static bool Le(GoValue arg1, GoValue arg2) => Lt(arg1, arg2) || Eq(arg1, [arg2]);

    /// <summary>HTMLEscapeString.</summary>
    public static string HtmlEscapeString(string s)
    {
        if (s.AsSpan().IndexOfAny("'\"&<>\0") < 0) return s;
        var sb = new StringBuilder(s.Length + 16);
        foreach (var c in s)
        {
            switch (c)
            {
                case '\0': sb.Append('\uFFFD'); break;
                case '"': sb.Append("&#34;"); break;
                case '\'': sb.Append("&#39;"); break;
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    static bool JsIsSpecial(int r) => r is '\\' or '\'' or '"' or '<' or '>' or '&' or '=' || r < ' ' || r >= 0x80;

    /// <summary>JSEscapeString.</summary>
    public static string JsEscapeString(string s)
    {
        var any = false;
        foreach (var c in s)
        {
            if (JsIsSpecial(c))
            {
                any = true;
                break;
            }
        }
        if (!any) return s;
        var sb = new StringBuilder(s.Length + 16);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (!JsIsSpecial(c))
            {
                sb.Append(c);
                continue;
            }
            if (c < 0x80)
            {
                switch (c)
                {
                    case '\\': sb.Append(@"\\"); break;
                    case '\'': sb.Append(@"\'"); break;
                    case '"': sb.Append("\\\""); break;
                    case '<': sb.Append(@"\u003C"); break;
                    case '>': sb.Append(@"\u003E"); break;
                    case '&': sb.Append(@"\u0026"); break;
                    case '=': sb.Append(@"\u003D"); break;
                    default: sb.Append(@"\u00").Append("0123456789ABCDEF"[c >> 4]).Append("0123456789ABCDEF"[c & 0xF]); break;
                }
                continue;
            }
            var r = GoQuote.RuneAt(s, i, out var w);
            if (GoQuote.IsPrint(r)) sb.Append(s, i, w);
            else sb.Append("\\u").Append(r.ToString("X4", CultureInfo.InvariantCulture));
            i += w - 1;
        }
        return sb.ToString();
    }

    /// <summary>url.QueryEscape.</summary>
    public static string QueryEscape(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        var sb = new StringBuilder(bytes.Length + 8);
        foreach (var b in bytes)
        {
            if (b is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~')
                sb.Append((char)b);
            else if (b == ' ') sb.Append('+');
            else sb.Append('%').Append("0123456789ABCDEF"[b >> 4]).Append("0123456789ABCDEF"[b & 0xF]);
        }
        return sb.ToString();
    }
}
