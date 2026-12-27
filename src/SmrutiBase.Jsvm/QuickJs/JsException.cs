namespace SmrutiBase.Jsvm.QuickJs;

/// <summary>
/// A JavaScript exception that reached .NET. <see cref="Exception.Message"/> is the thrown value as JavaScript's
/// <c>String(value)</c> writes it ("TypeError: x is not a function"); <see cref="JsName"/> and <see cref="JsStack"/>
/// are the error's <c>name</c> and <c>stack</c> when the value is an Error.
/// A .NET exception thrown by a host function and not caught in JavaScript comes back as itself, not as this type.
/// </summary>
internal class JsException : ScriptException
{
    internal JsException(string message, string? jsName, string? jsStack) : base(message)
    {
        JsName = jsName;
        JsStack = jsStack;
    }

    /// <summary>The error's <c>name</c> ("TypeError"), or null when the thrown value isn't an Error.</summary>
    public string? JsName { get; }

    /// <summary>The error's <c>stack</c>, or null.</summary>
    public string? JsStack { get; }

    /// <summary>True when the source failed to compile (a syntax error), not while it ran.</summary>
    public bool CompileError { get; internal set; }

    /// <summary>
    /// The error as goja's <c>Exception.Error()</c> writes it, which PocketBase prints and logs: the thrown value,
    /// then " at " and the innermost frame ("fn (file:line:col)"). goja also writes its bytecode position in
    /// parentheses after the column, which QuickJS-ng doesn't have. A syntax error is written as goja's compiler
    /// writes it, the position inside the message: "SyntaxError: file: Line 3:2 message".
    /// </summary>
    public string GojaText
    {
        get
        {
            if (JsStack is not { Length: > 0 } stack) return Message;
            // QuickJS-ng puts the position inside JSON.parse's input first ("at <input>:2:1"); goja's first frame is
            // JSON.parse itself ("parse (native)").
            var first = stack.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => !line.StartsWith("at <input>:", StringComparison.Ordinal)) ?? "";
            if (!first.StartsWith("at ", StringComparison.Ordinal)) return Message;
            first = first[3..];
            // QuickJS-ng names anonymous functions "<anonymous>" and a script's own code "<eval>"; goja writes no name
            // for either.
            foreach (var unnamed in (ReadOnlySpan<string>)["<anonymous> (", "<eval> ("])
                if (first.StartsWith(unnamed, StringComparison.Ordinal) && first.EndsWith(')')) first = first[unnamed.Length..^1];
            if (CompileError && System.Text.RegularExpressions.Regex.Match(first, @"^(.*):(\d+):(\d+)$") is { Success: true } m)
            {
                var prefix = (JsName ?? "SyntaxError") + ": ";
                var text = Message.StartsWith(prefix, StringComparison.Ordinal) ? Message[prefix.Length..] : Message;
                return prefix + m.Groups[1].Value + ": Line " + m.Groups[2].Value + ":" + m.Groups[3].Value + " " + text;
            }
            return Message + " at " + first;
        }
    }

    internal override string GoText => GojaText;

    // What the thrown value was, kept for another VM (ThrowHost): an Error's message, or any other value as exported
    // when it was thrown. A hook handler runs in a VM of its own, and its exception is released when its call ends,
    // before it reaches the VM that called the host function.
    internal string? JsMessage;
    internal object? Thrown;

    // The thrown value, held by the VM until the outermost call into it ends, so that a host function which lets
    // this exception pass throws the same value on into JavaScript (as goja does with a JavaScript exception that
    // passes through Go code).
    internal JsVm? Vm;
    internal JSValue Value;
}

/// <summary>Marks an array that stands for a Go []byte (<see cref="JsVm.NewByteSlice"/>).</summary>
internal sealed class GoByteSliceMark
{
    public static readonly GoByteSliceMark Instance = new();
}

/// <summary>What <see cref="JsVm.ToNetMarkingFunctions"/> gives for a JavaScript function.</summary>
internal sealed class JsFunctionMarker
{
    public static readonly JsFunctionMarker Instance = new();

    JsFunctionMarker() { }
}

/// <summary>
/// A Go function of the bindings, which goja hands to Go as the function itself: one with a Go name
/// (<c>$security.md5</c>, <paramref name="signature"/> is its number in <see cref="Binds.GoFuncs"/>) or a method that was
/// read from a Go object (<c>$app.findRecordById</c>, bound to <paramref name="self"/>). Any VM may call it.
/// </summary>
internal sealed class HostFunction(JsHostFunction body, int signature, int length, object? self)
{
    /// <summary>The signature of a method: what it takes isn't written down.</summary>
    public const int Method = ushort.MaxValue;

    public JsHostFunction Body { get; } = body;
    public int Signature { get; } = signature;
    public int Length { get; } = length;
    public object? Self { get; } = self;
}

/// <summary>JavaScript stopped by <see cref="JsVm.Interrupt"/> or by the VM's time limit. JavaScript can't catch it.</summary>
internal sealed class JsInterruptedException : JsException
{
    internal JsInterruptedException(string message, bool timedOut) : base(message, null, null) => TimedOut = timedOut;

    /// <summary>True when the time limit (<see cref="JsVmOptions.Timeout"/>) stopped it.</summary>
    public bool TimedOut { get; }
}

/// <summary>
/// An error object a script threw (<c>throw new BadRequestError(...)</c>) in a function it gave to a host function, on
/// its way out through that host function: the caller catches the same object, as goja throws its Exception on.
/// </summary>
internal sealed class JsThrownException(Exception thrown) : Exception(thrown.Message, thrown);
