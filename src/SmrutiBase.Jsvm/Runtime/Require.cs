using System.Globalization;
using System.Text;
using System.Text.Json;
using SmrutiBase.Jsvm.QuickJs;

namespace SmrutiBase.Jsvm.Runtime;

/// <summary>
/// goja_nodejs's <c>require.Registry</c> (the version PocketBase 0.43 pins): CommonJS modules for JavaScript hooks,
/// shared by every VM of the plugin. It keeps each module's source by path for the life of the app (goja keeps the
/// compiled program, so a changed file isn't read again), and the core modules (console, util, process) by name.
/// </summary>
internal sealed class RequireRegistry
{
    /// <summary>goja_nodejs's <c>ModuleLoader</c>: fills a core module's <c>module</c> object (exports).</summary>
    public delegate void ModuleLoader(JsRuntime runtime, JSValue module);

    readonly Lock _lock = new();
    readonly Dictionary<string, JsProgram> _compiled = new(StringComparer.Ordinal);
    readonly Dictionary<string, ModuleLoader> _builtin = new(StringComparer.Ordinal);

    public static readonly Exception InvalidModule = new RequireException("Invalid module");
    public static readonly Exception NoSuchBuiltInModule = new RequireException("No such built-in module");

    /// <summary>goja_nodejs's <c>RegisterCoreModule</c>: a Node.js core module, also loadable as "node:name".</summary>
    public void RegisterCoreModule(string name, ModuleLoader loader)
    {
        lock (_lock) _builtin[GoPathClean(name)] = loader;
    }

    internal ModuleLoader? Builtin(string name)
    {
        lock (_lock) return _builtin.GetValueOrDefault(name);
    }

    /// <summary>Adds the global <c>require</c> function to a VM (goja_nodejs's <c>Enable</c>).</summary>
    public RequireModule Enable(JsRuntime runtime)
    {
        // An item of the VM, so that its modules are let go with it: a module kept alive keeps the whole VM's memory.
        var module = runtime.Item("require", () => new RequireModule(this, runtime));
        runtime.SetFunction("require", 1, (vm, _, args) =>
        {
            var name = vm.ToNetString(JsVm.Arg(args, 0));
            return module.Require(name);
        });
        return module;
    }

    /// <summary>
    /// The module's source wrapped in a function, compiled once per VM (goja's getCompiledSource); throws
    /// <see cref="ModuleFileMissingException"/> when there is no such file.
    /// </summary>
    internal JsProgram Compiled(string path)
    {
        lock (_lock)
        {
            if (_compiled.TryGetValue(path, out var p)) return p;
            var s = Encoding.UTF8.GetString(ReadSource(path));
            if (GoFilepath.Ext(path) == ".json") s = "module.exports = JSON.parse('" + JsEscape(s) + "')";
            p = new JsProgram("(function(exports,require,module,__filename,__dirname){" + s + "\n})", path, false);
            _compiled[path] = p;
            return p;
        }
    }

    /// <summary>goja_nodejs's DefaultSourceLoader: the file's bytes; a missing file or a directory is "no module here".</summary>
    internal static byte[] ReadSource(string path)
    {
        try
        {
            if (Directory.Exists(path)) throw new ModuleFileMissingException();
            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or ArgumentException or NotSupportedException
                                       || (ex is IOException && OperatingSystem.IsWindows() && ex.HResult == unchecked((int)0x8007007B)))
        {
            // ERROR_INVALID_NAME on Windows, as goja_nodejs maps it
            throw new ModuleFileMissingException();
        }
        catch (UnauthorizedAccessException)
        {
            throw new RequireException("open " + path + ": " + (OperatingSystem.IsWindows() ? "Access is denied." : "permission denied"));
        }
        catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException)
        {
            throw new RequireException("open " + path + ": " + ex.Message);
        }
    }

    // Go's template.JSEscapeString: \ ' " < > & = escaped, other ASCII control characters as \u00XX, non-ASCII runes
    // that aren't printable (unicode.IsPrint) as \uXXXX with as many hex digits as the rune needs.
    static string JsEscape(string s)
    {
        var sb = new StringBuilder(s.Length + 16);
        foreach (var r in s.EnumerateRunes())
        {
            var c = r.Value;
            switch (c)
            {
                case '\\': sb.Append(@"\\"); break;
                case '\'': sb.Append(@"\'"); break;
                case '"': sb.Append(@"\"""); break;
                // Go writes these as backslash, "u" and four hex digits.
                case '<': sb.Append('\\').Append("u003C"); break;
                case '>': sb.Append('\\').Append("u003E"); break;
                case '&': sb.Append('\\').Append("u0026"); break;
                case '=': sb.Append('\\').Append("u003D"); break;
                default:
                    if (c < ' ') sb.Append(@"\u00").Append(c.ToString("X2", CultureInfo.InvariantCulture));
                    else if (c < 0x80 || IsPrint(r)) sb.Append(r.ToString());
                    else sb.Append(@"\u").Append(c.ToString("X4", CultureInfo.InvariantCulture));
                    break;
            }
        }
        return sb.ToString();
    }

    // Go's unicode.IsPrint: letters, marks, numbers, punctuation, symbols and the ASCII space.
    static bool IsPrint(Rune r) => r.Value == ' ' || Rune.GetUnicodeCategory(r) switch
    {
        UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter => true,
        UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark => true,
        UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber => true,
        UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation
            or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation
            or UnicodeCategory.FinalQuotePunctuation or UnicodeCategory.OtherPunctuation => true,
        UnicodeCategory.MathSymbol or UnicodeCategory.CurrencySymbol or UnicodeCategory.ModifierSymbol
            or UnicodeCategory.OtherSymbol => true,
        _ => false,
    };

    // Go's path.Clean (always forward slashes), as goja_nodejs's filepathClean uses it for module names.
    internal static string GoPathClean(string p)
    {
        if (p.Length == 0) return ".";
        var rooted = p[0] == '/';
        var parts = new List<string>();
        foreach (var part in p.Split('/'))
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

/// <summary>A require error with goja_nodejs's text, thrown into JavaScript as a Go error.</summary>
internal sealed class RequireException(string message) : Exception(message);

/// <summary>goja_nodejs's ModuleFileDoesNotExistError: the search goes on.</summary>
internal sealed class ModuleFileMissingException() : Exception("module file does not exist");

/// <summary>
/// One VM's <c>require</c> (goja_nodejs's <c>RequireModule</c>): its loaded modules by resolved path, and Node.js's
/// search: relative and absolute paths as a file (as is, .js, .json) or a directory (package.json's main, index.js,
/// index.json), core modules by name, then node_modules folders up from the calling module's folder.
/// </summary>
internal sealed class RequireModule(RequireRegistry registry, JsRuntime runtime) : IDisposable
{
    const string NodePrefix = "node:";

    readonly Dictionary<string, JSValue> _modules = new(StringComparer.Ordinal);
    readonly Dictionary<string, JSValue> _nodeModules = new(StringComparer.Ordinal);

    JsVm Vm => runtime.Vm;

    /// <summary>The module's exports (owned), read from its module object each time, as goja's module.Get("exports").</summary>
    public JSValue Require(string path) => Vm.Get(Resolve(path), "exports");

    // goja_nodejs's resolve: the Node.js module search (https://nodejs.org/api/modules.html#modules_all_together).
    JSValue Resolve(string modpath)
    {
        var start = "";
        if (!GoFilepath.IsAbs(modpath)) start = CurrentModulePath();
        var p = ResolvePath(start, modpath);
        JSValue? module;
        if (IsFileOrDirectoryPath(modpath))
        {
            if (_modules.TryGetValue(p, out var cached)) return cached;
            module = LoadAsFileOrDirectory(p);
            if (module is { } m) _modules[p] = Vm.Dup(m);
        }
        else
        {
            if (LoadNative(modpath) is { } native) return native;
            if (_nodeModules.TryGetValue(p, out var cached)) return cached;
            module = LoadNodeModules(modpath, start);
            if (module is { } m) _nodeModules[p] = Vm.Dup(m);
        }
        return module ?? throw RequireRegistry.InvalidModule;
    }

    // goja_nodejs's DefaultPathResolver.
    static string ResolvePath(string @base, string path)
    {
        var p = GoFilepath.Join(@base, GoFilepath.FromSlash(path));
        return GoFilepath.EvalSymlinks(p) ?? p;
    }

    // The folder of the script that called require (goja's CaptureCallStack: the frame above require's own), or ".".
    string CurrentModulePath() => Vm.ScriptName(1) is { } name ? GoFilepath.Dir(name) : ".";

    // A core module (console, util, process), also as "node:name"; null when the name isn't one.
    JSValue? LoadNative(string path)
    {
        if (_modules.TryGetValue(path, out var cached)) return cached;
        var loader = registry.Builtin(path);
        var withPrefix = false;
        if (loader is null && path.StartsWith(NodePrefix, StringComparison.Ordinal))
        {
            loader = registry.Builtin(path[NodePrefix.Length..]) ?? throw RequireRegistry.NoSuchBuiltInModule;
            withPrefix = true;
        }
        if (loader is null) return null;
        var module = CreateModuleObject();
        _modules[path] = module;
        if (withPrefix) _modules[path[NodePrefix.Length..]] = Vm.Dup(module);
        else if (!path.StartsWith(NodePrefix, StringComparison.Ordinal)) _modules[NodePrefix + path] = Vm.Dup(module);
        loader(runtime, module);
        return module;
    }

    JSValue? LoadAsFileOrDirectory(string path) => LoadAsFile(path) ?? LoadAsDirectory(path);

    JSValue? LoadAsFile(string path) => LoadModule(path) ?? LoadModule(path + ".js") ?? LoadModule(path + ".json");

    JSValue? LoadIndex(string modpath) => LoadModule(ResolvePath(modpath, "index.js")) ?? LoadModule(ResolvePath(modpath, "index.json"));

    JSValue? LoadAsDirectory(string modpath)
    {
        var p = ResolvePath(modpath, "package.json");
        byte[] buf;
        try
        {
            buf = RequireRegistry.ReadSource(p);
        }
        catch (Exception ex) when (ex is ModuleFileMissingException or RequireException)
        {
            return LoadIndex(modpath);
        }
        var main = PackageMain(buf);
        if (string.IsNullOrEmpty(main)) return LoadIndex(modpath);
        var m = ResolvePath(modpath, main);
        return LoadAsFile(m) ?? LoadIndex(m);
    }

    // Go's json.Unmarshal into struct{ Main string }: the "main" member, matched exactly first, else ignoring case;
    // null when the JSON is invalid or the member isn't a string (Unmarshal fails).
    static string? PackageMain(byte[] json)
    {
        try
        {
            using var doc = Json.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            JsonElement? match = null;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Name == "Main") { match = p.Value; break; }
                if (match is null && string.Equals(p.Name, "main", StringComparison.OrdinalIgnoreCase)) match = p.Value;
            }
            return match is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    JSValue? LoadNodeModule(string modpath, string start) => LoadAsFileOrDirectory(ResolvePath(start, modpath));

    JSValue? LoadNodeModules(string modpath, string start)
    {
        while (true)
        {
            var p = GoFilepath.Base(start) != "node_modules" ? GoFilepath.Join(start, "node_modules") : start;
            if (LoadNodeModule(modpath, p) is { } module) return module;
            if (start == "..") break; // Dir("..") is "."
            var parent = GoFilepath.Dir(start);
            if (parent == start) break;
            start = parent;
        }
        return null;
    }

    JSValue CreateModuleObject()
    {
        var module = Vm.NewObject();
        Vm.Set(module, "exports", Vm.NewObject());
        return module;
    }

    // goja_nodejs's loadModule: the module object is cached before its code runs (so cycles see the partial exports),
    // and dropped again when loading fails; a missing file is no module (null), any other error is thrown.
    JSValue? LoadModule(string path)
    {
        if (_modules.TryGetValue(path, out var cached)) return cached;
        var module = CreateModuleObject();
        _modules[path] = module;
        try
        {
            LoadModuleFile(path, module);
            return module;
        }
        catch (Exception ex)
        {
            _modules.Remove(path);
            Vm.Free(module);
            if (ex is ModuleFileMissingException) return null;
            throw;
        }
    }

    void LoadModuleFile(string path, JSValue module)
    {
        var program = registry.Compiled(path);
        JSValue f;
        try
        {
            f = runtime.Run(program);
        }
        catch (JsException ex) when (ex.CompileError)
        {
            // goja_nodejs compiles with goja.Compile, whose *CompilerSyntaxError isn't a JavaScript exception, so
            // require throws it as a GoError: "GoError: SyntaxError: file: Line 3:2 message" in JavaScript, and the
            // compiler's text where it ends a handler.
            throw new RequireException(ex.GojaText);
        }
        try
        {
            if (!Vm.IsFunction(f)) throw RequireRegistry.InvalidModule;
            var exports = Vm.Get(module, "exports");
            var require = runtime.GetGlobal("require");
            var filename = Vm.NewString(path);
            var dirname = Vm.NewString(GoFilepath.Dir(path));
            try
            {
                Vm.Free(Vm.Call(f, exports, exports, require, module, filename, dirname));
            }
            finally
            {
                Vm.Free(exports);
                Vm.Free(require);
                Vm.Free(filename);
                Vm.Free(dirname);
            }
        }
        finally
        {
            Vm.Free(f);
        }
    }

    static bool IsFileOrDirectoryPath(string path)
    {
        var result = path is "." or ".." || path.StartsWith('/') || path.StartsWith("./", StringComparison.Ordinal) || path.StartsWith("../", StringComparison.Ordinal);
        if (OperatingSystem.IsWindows())
            result = result || path.StartsWith(@".\", StringComparison.Ordinal) || path.StartsWith(@"..\", StringComparison.Ordinal) || GoFilepath.IsAbs(path);
        return result;
    }

    public void Dispose()
    {
        foreach (var m in _modules.Values) Vm.Free(m);
        foreach (var m in _nodeModules.Values) Vm.Free(m);
        _modules.Clear();
        _nodeModules.Clear();
    }
}
