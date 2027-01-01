using System.Collections.Frozen;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Template;

namespace SmrutiBase.Jsvm.Binds;

using GoKind = SmrutiBase.Jsvm.Template.GoKind;

/// <summary>
/// The Go functions that PocketBase binds as they are and that a template can use when a script gives them to it:
/// <c>$template.addFuncs({ md5: $security.md5 })</c>, <c>{{call .join "a" "b"}}</c>. Each by the name that Go gives it, with
/// its signature: html/template checks the arguments by it, before the function runs. A function that isn't here is a
/// script's own to a template, which can't call it (as in PocketBase, where a template can't call a script's function).
/// </summary>
internal static class GoFuncs
{
    public const string Core = "ganigeorgiev.com/pocketbase/pocketbase/plugins/jsvm.BindCore.";
    const string Security = "ganigeorgiev.com/pocketbase/pocketbase/tools/security.", BindSecurity = "ganigeorgiev.com/pocketbase/pocketbase/plugins/jsvm.BindSecurity.";
    const string Filepath = "path/filepath.", Inflector = InflectorBinds.Inflector;

    static readonly GoTType Text = GoTType.String, Int = GoTType.Int, Bool = GoTType.Bool, Error = GoTType.Error, Any = GoTType.EmptyInterface, Bytes = GoTType.Bytes;
    static readonly GoTType Texts = GoTType.SliceOf(GoTType.String), Mode = new("fs.FileMode", GoKind.Uint32);

    static GoTType F(GoTType[] takes, GoTType[] gives, bool variadic = false) => GoTType.Func(takes, gives, variadic);

    static GoTType Interface(string name) => new(name, GoKind.Interface) { NumMethod = 1 };

    static readonly (string Name, GoTType Type)[] All =
    [
        (Core + "func1", F([Interface("io.Reader"), Int], [Text, Error])), // readerToString
        (Core + "func2", F([Any, Int], [Bytes, Error])), // toBytes
        (Core + "func3", F([Any, Int], [Text, Error])), // toString

        (Security + "MD5", F([Text], [Text])),
        (Security + "SHA256", F([Text], [Text])),
        (Security + "SHA512", F([Text], [Text])),
        (Security + "HS256", F([Text, Text], [Text])),
        (Security + "HS512", F([Text, Text], [Text])),
        (Security + "Equal", F([Text, Text], [Bool])),
        (Security + "RandomString", F([Int], [Text])),
        (Security + "RandomStringByRegex", F([Text, GoTType.SliceOf(new("syntax.Flags", GoKind.Uint16))], [Text, Error], variadic: true)),
        (Security + "RandomStringWithAlphabet", F([Int, Text], [Text])),
        (Security + "PseudorandomString", F([Int], [Text])),
        (Security + "PseudorandomStringWithAlphabet", F([Int, Text], [Text])),
        (Security + "Encrypt", F([Bytes, Text], [Text, Error])),
        (BindSecurity + "func1", F([Text], [GoTType.MapStringAny, Error])), // parseUnverifiedJWT
        (BindSecurity + "func2", F([Text, Text], [GoTType.MapStringAny, Error])), // parseJWT
        (BindSecurity + "func3", F([GoTType.MapStringAny, Text, Int], [Text, Error])), // createJWT
        (BindSecurity + "func4", F([Text, Text], [Text, Error])), // decrypt

        (Inflector + "UcFirst", F([Text], [Text])),
        (Inflector + "Sentenize", F([Text], [Text])),
        (Inflector + "Snakecase", F([Text], [Text])),
        (Inflector + "Camelize", F([Text], [Text])),
        (Inflector + "Slugify", F([Text, Text], [Text])),
        (Inflector + "Singularize", F([Text], [Text])),

        (Filepath + "Base", F([Text], [Text])),
        (Filepath + "Clean", F([Text], [Text])),
        (Filepath + "Dir", F([Text], [Text])),
        (Filepath + "Ext", F([Text], [Text])),
        (Filepath + "FromSlash", F([Text], [Text])),
        (Filepath + "Glob", F([Text], [Texts, Error])),
        (Filepath + "IsAbs", F([Text], [Bool])),
        (Filepath + "Join", F([Texts], [Text], variadic: true)),
        (Filepath + "Match", F([Text, Text], [Bool, Error])),
        (Filepath + "Rel", F([Text, Text], [Text, Error])),
        (Filepath + "Split", F([Text], [Text, Text])),
        (Filepath + "SplitList", F([Text], [Texts])),
        (Filepath + "ToSlash", F([Text], [Text])),
        (Filepath + "Walk", F([Text, new("filepath.WalkFunc", GoKind.Func)], [Error])),
        (Filepath + "WalkDir", F([Text, new("fs.WalkDirFunc", GoKind.Func)], [Error])),

        ("os.Exit", F([Int], [])),
        ("os.Getenv", F([Text], [Text])),
        ("os.DirFS", F([Text], [Interface("fs.FS")])),
        ("os.Stat", F([Text], [Interface("fs.FileInfo"), Error])),
        ("os.ReadFile", F([Text], [Bytes, Error])),
        ("os.WriteFile", F([Text, Bytes, Mode], [Error])),
        ("os.ReadDir", F([Text], [GoTType.SliceOf(Interface("fs.DirEntry")), Error])),
        ("os.TempDir", F([], [Text])),
        ("os.Truncate", F([Text, GoTType.Int64], [Error])),
        ("os.Getwd", F([], [Text, Error])),
        ("os.Mkdir", F([Text, Mode], [Error])),
        ("os.MkdirAll", F([Text, Mode], [Error])),
        ("os.Rename", F([Text, Text], [Error])),
        ("os.Remove", F([Text], [Error])),
        ("os.RemoveAll", F([Text], [Error])),
    ];

    static readonly FrozenDictionary<string, int> Numbers = All.Select((f, i) => new KeyValuePair<string, int>(f.Name, i + 1)).ToFrozenDictionary(StringComparer.Ordinal);

    // a method of a Go object: its arguments are checked when it runs, as in a script
    static readonly GoTType AnyMethod = F([GoTType.SliceAny], [Any], variadic: true), NoArgsMethod = F([], [Any]);

    /// <summary>The number of a Go function's signature, or 0 for a function that isn't here.</summary>
    public static int NumberOf(string goName) => Numbers.GetValueOrDefault(goName);

    public static GoTType TypeOf(HostFunction f) => f.Signature != HostFunction.Method ? All[f.Signature - 1].Type : f.Length == 0 ? NoArgsMethod : AnyMethod;

    /// <summary>The function as a template's value. It runs in the VM that renders the template.</summary>
    public static GoValue ValueOf(HostFunction f)
    {
        var type = TypeOf(f);
        return GoValue.Of(type, new GoFunc(type, args => TemplateBuiltins.CurrentHosts is VmHostResolver vm
            ? vm.Call(f, args)
            : throw new GoCallError("reflect: call of a function that can't be called from a template")));
    }

    /// <summary>What a call gave, with the type of Go's result.</summary>
    public static GoValue Result(HostFunction f, GoValue value)
    {
        var type = TypeOf(f).Out[0];
        if (type.Kind == GoKind.Interface) return GoValue.Iface(type, value);
        return !value.IsValid ? GoValue.Of(type, null) : value.Type == type ? value : GoValue.Of(type, value.Data);
    }
}
