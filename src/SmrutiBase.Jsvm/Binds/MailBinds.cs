using System.Text.Json;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;
using SmrutiBase.Mail;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// PocketBase's mail API for JavaScript (B9 phase 2 step 4): <c>$mails</c> (its BindMails), the <c>MailerMessage</c>
/// constructor, <c>$app.newMailClient()</c>, and <c>e.mailer</c> and <c>e.message</c> of the mailer hooks, shown as goja
/// shows the Go values. A mailer.Message is a Go struct object: its fields are own properties, and nothing else can be
/// added to it. Its <c>from</c> is a net/mail.Address object. Its <c>to</c>, <c>cc</c> and <c>bcc</c> are Go slices:
/// arrays (Array.isArray holds, the array methods work) whose items are address objects. Its <c>headers</c> and
/// attachments are Go maps. Assigning converts the value as goja's toReflectValue does, with its error texts. The error
/// is thrown in strict-mode code and by built-in functions, and ignored in sloppy-mode code (<see cref="JsVm.CallerThrows"/>).
/// Caching follows goja's: a struct or slice field gives the same object until the field is assigned, and an object a
/// script kept keeps the old value after that (goja's copyReflectValueWrapper).
/// </summary>
internal static class MailBinds
{
    // ---- the classes ----------------------------------------------------------------------------------------------

    internal static readonly JsClass<MailMessage> MessageClass = GoStruct(new JsClass<MailMessage>("Message"), DecorateMessage);

    internal static readonly JsClass<AddressRef> AddressClass =
        GoStruct(new JsClass<AddressRef>("Address").Stringer(a => a.Value.ToString()), DecorateAddress);

    internal static readonly JsClass<MailClient> ClientClass = GoStruct(new JsClass<MailClient>("Mailer"), DecorateClient);

    static JsClass<T> GoStruct<T>(JsClass<T> c, Action<JsRuntime, JSValue, object> decorate)
    {
        c.GoStruct = true;
        c.Decorate = decorate;
        return c;
    }

    /// <summary>Makes sure the classes above are registered.</summary>
    public static void Init() => GC.KeepAlive(MessageClass);

    // mailer.Message's fields: the JavaScript name, Go's field name and Go's type, in the struct's order (MailField's).
    static readonly (string Js, string Go, string Type)[] Fields =
    [
        ("from", "From", "mail.Address"), ("to", "To", "[]mail.Address"), ("bcc", "Bcc", "[]mail.Address"), ("cc", "Cc", "[]mail.Address"),
        ("subject", "Subject", "string"), ("html", "HTML", "string"), ("text", "Text", "string"),
        ("headers", "Headers", "map[string]string"), ("attachments", "Attachments", "map[string]io.Reader"),
        ("inlineAttachments", "InlineAttachments", "map[string]io.Reader"),
    ];

    static readonly (string Js, string Go)[] SmtpFields =
        [("tls", "TLS"), ("port", "Port"), ("host", "Host"), ("username", "Username"), ("password", "Password"), ("authMethod", "AuthMethod"), ("localName", "LocalName")];

    const string AddressType = "mail.Address", ListType = "[]mail.Address";
    const string NilPanic = "runtime error: invalid memory address or nil pointer dereference";

    internal static MailMessage NewMessage() => new() { From = new("", "") };

    // ---- the globals -------------------------------------------------------------------------------------------------

    /// <summary>PocketBase's BindMails (<c>$mails</c>) and BindCore's <c>MailerMessage</c>, in every VM.</summary>
    public static void Bind(JsRuntime rt)
    {
        var vm = rt.Vm;
        // structConstructor: a message whose fields are set from the argument's keys when goja exports it as a
        // map[string]any (a plain object), each from its exported value; a key that isn't a field, or a value that
        // can't be converted, is skipped without an error.
        CoreBinds.Constructor(rt, "MailerMessage", 0, MessageClass, (v, args) =>
        {
            var m = NewMessage();
            var data = JsVm.Arg(args, 0);
            if (!ExportsAsMap(v, data)) return m;
            foreach (var key in v.Keys(data))
            {
                var f = Array.FindIndex(Fields, x => x.Js == key);
                if (f < 0) continue;
                var value = v.Get(data, key);
                try
                {
                    SetField(v, m, (MailField)f, value, exported: true);
                }
                finally
                {
                    v.Free(value);
                }
            }
            return m;
        });

        var mails = vm.NewObject();
        try
        {
            Function(vm, mails, "sendRecordPasswordReset", 2, c =>
            {
                var (app, record) = AuthArgs(c);
                CoreBinds.Wait(Mailer.SendRecordPasswordResetAsync(app.State, record));
            });
            Function(vm, mails, "sendRecordVerification", 2, c =>
            {
                var (app, record) = AuthArgs(c);
                CoreBinds.Wait(Mailer.SendRecordVerificationAsync(app.State, record));
            });
            Function(vm, mails, "sendRecordChangeEmail", 3, c =>
            {
                var (app, record) = AuthArgs(c);
                CoreBinds.Wait(Mailer.SendRecordChangeEmailAsync(app.State, record, Str(c.Vm, c[2], exported: false)));
            });
            Function(vm, mails, "sendRecordOTP", 4, c =>
            {
                var (app, record) = MailArgs(c);
                CoreBinds.Wait(Mailer.SendRecordOtpAsync(app.State, record, Str(c.Vm, c[2], exported: false), Str(c.Vm, c[3], exported: false)));
            });
            Function(vm, mails, "sendRecordAuthAlert", 3, c =>
            {
                var (app, record) = MailArgs(c);
                CoreBinds.Wait(Mailer.SendRecordAuthAlertAsync(app.State, record, Str(c.Vm, c[2], exported: false)));
            });
        }
        catch
        {
            vm.Free(mails);
            throw;
        }
        rt.SetGlobal("$mails", mails);
    }

    // net/mail.Address has no JSON names of its own
    static readonly GoShape AddressForm = GoShape.Struct("mail.Address", ("Name", GoShape.String), ("Address", GoShape.String));

    static readonly GoShape ReadersForm = GoShape.Map(GoShape.Custom("io.Reader", _ => "cannot derive concrete type for nil interface with finite type set"), "map[string]io.Reader");

    static readonly GoShape MessageForm = GoShape.Struct("mailer.Message",
        ("from", AddressForm), ("to", GoShape.Slice(AddressForm)), ("bcc", GoShape.Slice(AddressForm)), ("cc", GoShape.Slice(AddressForm)),
        ("subject", GoShape.String), ("html", GoShape.String), ("text", GoShape.String), ("headers", GoShape.Map(GoShape.String)),
        ("attachments", ReadersForm), ("inlineAttachments", ReadersForm));

    /// <summary>Go's json.Unmarshal into a mailer.Message: the members that are there replace their fields.</summary>
    internal static void Unmarshal(MailMessage m, JsonElement json)
    {
        if (MessageForm.Check(json, exactNames: true) is { } error) throw new GoError(error);
        static MailAddress Address(JsonElement e) => new(Field.Str(e, "Address"), Field.Str(e, "Name"));
        static List<MailAddress> List(JsonElement e) => e.ValueKind == JsonValueKind.Null ? [] : [.. e.EnumerateArray().Select(Address)];
        foreach (var p in json.EnumerateObject())
            switch (p.Name)
            {
                case "from": m.From = Address(p.Value); break;
                case "to": m.To = List(p.Value); break;
                case "cc": m.Cc = List(p.Value); break;
                case "bcc": m.Bcc = List(p.Value); break;
                case "subject": m.Subject = p.Value.GetString() ?? ""; break;
                case "html": m.Html = p.Value.GetString() ?? ""; break;
                case "text": m.Text = p.Value.GetString() ?? ""; break;
                case "headers":
                    if (p.Value.ValueKind == JsonValueKind.Null) m.Headers.Clear();
                    else foreach (var h in p.Value.EnumerateObject()) m.Headers[h.Name] = h.Value.GetString() ?? "";
                    break;
            }
    }

    delegate void JsAction(JsCall call);

    static void Function(JsVm vm, JSValue obj, string name, int length, JsAction action) =>
        vm.Define(obj, name, vm.NewFunction(name, length, (v, th, args) =>
        {
            action(new JsCall(v, th, args));
            return JSValue.Undefined;
        }));

    // mails.SendRecordVerification, SendRecordPasswordReset and SendRecordChangeEmail make the token first: a record
    // that isn't an auth record is an error, no record (or a zero one) a nil pointer panic; then the app.
    static (SmrutiApp App, Rec Record) AuthArgs(JsCall c)
    {
        var app = AppArg(c.Vm, c[0]);
        var record = RecordArg(c.Vm, c[1]) ?? throw new GoPanicException(NilPanic);
        if (!record.Collection.IsAuth) throw new GoError("not an auth collection record");
        return (app ?? throw new GoPanicException(NilPanic), record);
    }

    // mails.SendRecordOTP and SendRecordAuthAlert: any record (one that isn't an auth record gets an empty email).
    static (SmrutiApp App, Rec Record) MailArgs(JsCall c)
    {
        var app = AppArg(c.Vm, c[0]) ?? throw new GoPanicException(NilPanic);
        var record = RecordArg(c.Vm, c[1]) ?? throw new GoPanicException(NilPanic);
        return (app, record);
    }

    // A core.App parameter: nullish is nil, the app itself, anything else an error.
    static SmrutiApp? AppArg(JsVm vm, JSValue v)
    {
        if (v.IsNullish) return null;
        if (vm.GetHost(v) is SmrutiApp app) return app;
        throw Param(0, "could not convert " + SecurityBinds.GoString(vm, v) + " to core.App");
    }

    // A *core.Record parameter: nullish is nil, a record itself; any other object a new zero Record (none of its
    // exported fields is found on the object), which the mail functions can't use (null here); anything else an error.
    static Rec? RecordArg(JsVm vm, JSValue v)
    {
        if (v.IsNullish) return null;
        switch (vm.GetHost(v))
        {
            case Rec r: return r;
            case IJsProxy { Target: Rec r }: return r;
        }
        if (v.IsObject) return null;
        throw Param(1, "could not convert " + SecurityBinds.GoString(vm, v) + " to core.Record");
    }

    static JsErrorException Param(int index, string message) =>
        new(JsErrorKind.TypeError, "could not convert function call parameter " + index + ": " + message);

    // What goja's Export makes a map[string]any of: a plain object (not an array, a function, a date, bytes, a Proxy
    // or a Go value).
    static bool ExportsAsMap(JsVm vm, JSValue v) =>
        v.IsObject && vm.GetHost(v) is null && !vm.IsProxy(v) && !vm.IsFunction(v) && !vm.IsDate(v) && !vm.IsArray(v) && vm.BytesOf(v) is null;

    // ---- the mailer hooks' events ----------------------------------------------------------------------------------

    /// <summary>
    /// <c>e.message = value</c>: a message itself is put in its place, nullish leaves none (Go's nil pointer), and any
    /// other object is converted into the event's message (a new one when there is none) as goja converts an object
    /// into the struct a pointer field points to.
    /// </summary>
    internal static void SetEventMessage(JsVm vm, MailerEvent e, JSValue v) => SetMessage(vm, e.Message, m => e.Message = m!, v);

    internal static void SetMessage(JsVm vm, MailMessage? current, Action<MailMessage?> set, JSValue v)
    {
        if (v.IsNullish)
        {
            set(null);
            return;
        }
        if (vm.GetHost(v) is MailMessage m)
        {
            set(m);
            return;
        }
        if (!v.IsObject)
        {
            Fail(vm, "Go struct conversion error: could not convert " + SecurityBinds.GoString(vm, v) + " to mailer.Message");
            return;
        }
        var target = current ?? NewMessage();
        set(target);
        if (MessageInto(vm, v, target, exported: false) is { } error) Fail(vm, "Go struct conversion error: " + error);
    }

    /// <summary><c>e.mailer = value</c>: a mail client, or nullish for none (an interface field).</summary>
    internal static void SetEventMailer(JsVm vm, MailerEvent e, JSValue v)
    {
        if (v.IsNullish) e.Mailer = null!;
        else if (vm.GetHost(v) is MailClient client) e.Mailer = client;
        else Fail(vm, "Go struct conversion error: could not convert " + SecurityBinds.GoString(vm, v) + " to mailer.Mailer");
    }

    // ---- conversions (goja's toReflectValue) ------------------------------------------------------------------------

    // A conversion error: a TypeError where goja's would throw (strict-mode code, built-in functions), else nothing.
    static void Fail(JsVm vm, string message)
    {
        if (vm.CallerThrows) throw new JsErrorException(JsErrorKind.TypeError, message);
    }

    // A Go string: nullish is "", a symbol its description; anything else String(value). An exported value (the
    // constructor's) is a Go value by then: a date is a time.Time, whose text is Go's Time.String() in the local zone.
    static string Str(JsVm vm, JSValue v, bool exported)
    {
        if (v.IsNullish) return "";
        if (v.IsSymbol)
        {
            var description = vm.Get(v, "description");
            try
            {
                return description.IsUndefined ? "" : vm.ToNetString(description);
            }
            finally
            {
                vm.Free(description);
            }
        }
        if (exported && vm.IsDate(v))
            return JsConvert.Export(vm, v) is DateTime local ? GoTime.From(local).ToString() : "";
        return vm.ToNetString(v);
    }

    // Whether a struct conversion finds the key on the object: anywhere on it (goja's getStr), or among the own
    // enumerable keys of an exported plain object (a map[string]any by then).
    static bool Present(JsVm vm, JSValue obj, string key, bool exported) =>
        exported && vm.GetHost(obj) is null && !vm.IsProxy(obj) ? vm.Keys(obj).Contains(key) : vm.Has(obj, key);

    static MailAddress Normal(MailAddress a) => new(a.Address ?? "", a.Name ?? "");

    // A mail.Address: nullish is the zero address, an address object its value; any other object is converted into
    // the current value field by field (the fields it has); anything else is an error.
    static string? ToAddress(JsVm vm, JSValue v, MailAddress current, bool exported, out MailAddress result)
    {
        result = Normal(current);
        if (v.IsNullish)
        {
            result = new("", "");
            return null;
        }
        if (!v.IsObject) return "could not convert " + SecurityBinds.GoString(vm, v) + " to " + AddressType;
        if (vm.GetHost(v) is AddressRef r)
        {
            result = r.Value;
            return null;
        }
        var name = result.Name;
        var address = result.Address;
        if (Present(vm, v, "name", exported)) name = StrOf(vm, v, "name", exported);
        if (Present(vm, v, "address", exported)) address = StrOf(vm, v, "address", exported);
        result = new(address, name);
        return null;
    }

    static string StrOf(JsVm vm, JSValue obj, string key, bool exported)
    {
        var value = vm.Get(obj, key);
        try
        {
            return Str(vm, value, exported);
        }
        finally
        {
            vm.Free(value);
        }
    }

    // A []mail.Address: nullish is an empty (nil) slice, another slice of addresses a copy of it, an array or array-
    // like object its elements (an object with its own iterator is read through Array.from). The new slice is put in
    // place first, so an element that can't be converted leaves the ones before it (goja's exportToArrayOrSlice).
    static string? ToList(JsVm vm, JSValue v, Action<List<MailAddress>> set, bool exported)
    {
        if (v.IsNullish)
        {
            set([]);
            return null;
        }
        if (vm.ProxyGoValue(v) is AddressList other)
        {
            set([.. other.Items]);
            return null;
        }
        if (!v.IsObject) return "could not convert " + SecurityBinds.GoString(vm, v) + " to " + ListType;
        var st = State(JsRuntime.Of(vm));
        var source = vm.Call(st.Values, JSValue.Undefined, v);
        try
        {
            var count = LengthOf(vm, source);
            var list = new List<MailAddress>(Math.Min(count, 1 << 16));
            for (var i = 0; i < count; i++) list.Add(new("", ""));
            set(list);
            for (var i = 0; i < count; i++)
            {
                var e = vm.GetIndex(source, (uint)i);
                try
                {
                    if (ToAddress(vm, e, list[i], exported, out var a) is { } error)
                        return "could not convert array element " + SecurityBinds.GoString(vm, e) + " to " + ListType + " at " + i + ": " + error;
                    if (i < list.Count) list[i] = a;
                }
                finally
                {
                    vm.Free(e);
                }
            }
            return null;
        }
        finally
        {
            vm.Free(source);
        }
    }

    // ToLength(obj.length), as a slice length.
    static int LengthOf(JsVm vm, JSValue obj)
    {
        var length = vm.Get(obj, "length");
        double d;
        try
        {
            d = length.IsUndefined ? 0 : vm.ToNumber(length);
        }
        finally
        {
            vm.Free(length);
        }
        if (double.IsNaN(d) || d <= 0) return 0;
        return SliceLength(Math.Floor(d));
    }

    // Go can't make a slice this long (it runs out of memory); a panic here.
    static int SliceLength(double n) =>
        n > MaxSlice ? throw new GoPanicException("runtime error: makeslice: len out of range") : (int)n;

    const int MaxSlice = 1 << 24;

    // A map[string]string: nullish is an empty (nil) map, another such map the same map (Go's maps are references),
    // any other object a new map of its own enumerable keys, each value as a string.
    static string? ToStringMap(JsVm vm, JSValue v, Action<Dictionary<string, string>> set, bool exported)
    {
        if (v.IsNullish)
        {
            set(new(StringComparer.Ordinal));
            return null;
        }
        if (vm.ProxyGoValue(v) is Dictionary<string, string> same)
        {
            set(same);
            return null;
        }
        if (!v.IsObject) return "could not convert " + SecurityBinds.GoString(vm, v) + " to map[string]string";
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        set(map);
        foreach (var key in vm.Keys(v)) map[key] = StrOf(vm, v, key, exported);
        return null;
    }

    // A map[string]io.Reader: as a map[string]string, each value nullish (none) or a reader; the new map is put in
    // place first, so a value that isn't a reader leaves the keys before it.
    static string? ToReaderMap(JsVm vm, JSValue v, Action<Dictionary<string, Stream>> set)
    {
        const string Type = "map[string]io.Reader";
        if (v.IsNullish)
        {
            set(new(StringComparer.Ordinal));
            return null;
        }
        if (vm.ProxyGoValue(v) is Dictionary<string, Stream> same)
        {
            set(same);
            return null;
        }
        if (!v.IsObject) return "could not convert " + SecurityBinds.GoString(vm, v) + " to " + Type;
        var map = new Dictionary<string, Stream>(StringComparer.Ordinal);
        set(map);
        foreach (var key in vm.Keys(v))
        {
            var value = vm.Get(v, key);
            try
            {
                if (ToReader(vm, value, out var reader) is { } error)
                    return "could not convert map value " + SecurityBinds.GoString(vm, value) + " to " + Type + " at key " + key + ": " + error;
                map[key] = reader!;
            }
            finally
            {
                vm.Free(value);
            }
        }
        return null;
    }

    static string? ToReader(JsVm vm, JSValue v, out Stream? reader)
    {
        reader = null;
        if (v.IsNullish) return null;
        if (vm.GetHost(v) is Stream s)
        {
            reader = s;
            return null;
        }
        return "could not convert " + SecurityBinds.GoString(vm, v) + " to io.Reader";
    }

    // One field of a message, converted from a value; the error, or null.
    static string? SetField(JsVm vm, MailMessage m, MailField f, JSValue v, bool exported)
    {
        switch (f)
        {
            case MailField.From:
            {
                var error = ToAddress(vm, v, m.From, exported, out var a);
                if (error is null) m.From = a;
                return error;
            }
            case MailField.To: return ToList(vm, v, l => m.To = l, exported);
            case MailField.Bcc: return ToList(vm, v, l => m.Bcc = l, exported);
            case MailField.Cc: return ToList(vm, v, l => m.Cc = l, exported);
            case MailField.Subject: m.Subject = Str(vm, v, exported); return null;
            case MailField.Html: m.Html = Str(vm, v, exported); return null;
            case MailField.Text: m.Text = Str(vm, v, exported); return null;
            case MailField.Headers: return ToStringMap(vm, v, d => m.Headers = d, exported);
            case MailField.Attachments: return ToReaderMap(vm, v, d => m.Attachments = d);
            default: return ToReaderMap(vm, v, d => m.InlineAttachments = d);
        }
    }

    // An object converted into a mailer.Message field by field (the fields it has, in the struct's order), as goja
    // converts an object to a struct; the first error, with goja's words around it.
    static string? MessageInto(JsVm vm, JSValue v, MailMessage m, bool exported)
    {
        for (var i = 0; i < Fields.Length; i++)
        {
            var (js, go, type) = Fields[i];
            if (!Present(vm, v, js, exported)) continue;
            var value = vm.Get(v, js);
            try
            {
                if (SetField(vm, m, (MailField)i, value, exported) is { } error)
                    return "could not convert struct value " + SecurityBinds.GoString(vm, value) + " to " + type + " for field " + go + ": " + error;
            }
            finally
            {
                vm.Free(value);
            }
        }
        return null;
    }

    internal static List<MailAddress> ListOf(MailMessage m, MailField f)
    {
        var list = f switch { MailField.To => m.To, MailField.Bcc => m.Bcc, _ => m.Cc };
        if (list is not null) return list;
        list = [];
        SetList(m, f, list);
        return list;
    }

    static void SetList(MailMessage m, MailField f, List<MailAddress> list)
    {
        switch (f)
        {
            case MailField.To: m.To = list; break;
            case MailField.Bcc: m.Bcc = list; break;
            default: m.Cc = list; break;
        }
    }

    // ---- the message object ------------------------------------------------------------------------------------------

    // The message's fields as own enumerable accessors, shared by every message in the VM.
    static void DecorateMessage(JsRuntime rt, JSValue obj, object value)
    {
        var st = State(rt);
        foreach (var (js, _, _) in Fields)
        {
            var (get, set) = st.Accessor("message." + js);
            rt.Vm.DefineAccessor(obj, js, get, set, enumerable: true, configurable: false);
        }
    }

    static JSValue GetMessageField(JsVm vm, JSValue self, MailField f)
    {
        if (vm.GetHost(self) is not MailMessage m) return JSValue.Undefined;
        var rt = JsRuntime.Of(vm);
        switch (f)
        {
            case MailField.From:
                return Cached(rt, self, "from", () => vm.ToJs(new AddressRef(m)));
            case MailField.To or MailField.Bcc or MailField.Cc:
                return Cached(rt, self, Fields[(int)f].Js, () => NewListView(rt, new AddressList(m, f)));
            case MailField.Subject: return vm.NewString(m.Subject ?? "");
            case MailField.Html: return vm.NewString(m.Html ?? "");
            case MailField.Text: return vm.NewString(m.Text ?? "");
            case MailField.Headers: return NewMapView(rt, m.Headers ??= new(StringComparer.Ordinal));
            case MailField.Attachments: return NewMapView(rt, m.Attachments ??= new(StringComparer.Ordinal));
            default: return NewMapView(rt, m.InlineAttachments ??= new(StringComparer.Ordinal));
        }
    }

    // goja's objectGoReflect._put: a struct or slice field's cached object is given a copy of the old value first; if
    // the conversion fails, it is put back on the field and the error is a TypeError where goja throws one; otherwise
    // the field gets a new object next time.
    static void SetMessageField(JsVm vm, JSValue self, MailField f, JSValue v)
    {
        if (vm.GetHost(self) is not MailMessage m) return;
        var rt = JsRuntime.Of(vm);
        string? error;
        if (f is MailField.From or MailField.To or MailField.Bcc or MailField.Cc)
        {
            var key = Fields[(int)f].Js;
            var cache = State(rt).Cache(self);
            var cached = vm.Get(cache, key);
            try
            {
                var address = vm.GetHost(cached) as AddressRef;
                var list = vm.ProxyGoValue(cached) as AddressList;
                address?.Detach();
                list?.Detach();
                error = SetField(vm, m, f, v, exported: false);
                if (error is null)
                {
                    if (cached.IsObject) vm.Delete(cache, key);
                }
                else
                {
                    address?.Attach(m);
                    list?.Attach(m, f);
                }
            }
            finally
            {
                vm.Free(cached);
                vm.Free(cache);
            }
        }
        else error = SetField(vm, m, f, v, exported: false);
        if (error is not null) Fail(vm, "Go struct conversion error: " + error);
    }

    // The object cached under key for self, or a new one made and cached (owned).
    internal static JSValue Cached(JsRuntime rt, JSValue self, string key, Func<JSValue> make)
    {
        var vm = rt.Vm;
        var cache = State(rt).Cache(self);
        try
        {
            var cached = vm.Get(cache, key);
            if (cached.IsObject) return cached;
            vm.Free(cached);
            var made = make();
            vm.Set(cache, key, vm.Dup(made));
            return made;
        }
        finally
        {
            vm.Free(cache);
        }
    }

    // Forgets the object cached under key for self, so the next read makes a new one.
    internal static void Uncache(JsRuntime rt, JSValue self, string key)
    {
        var cache = State(rt).Cache(self);
        try
        {
            rt.Vm.Delete(cache, key);
        }
        finally
        {
            rt.Vm.Free(cache);
        }
    }

    // Caches value (taken) under key for self.
    internal static void SetCached(JsRuntime rt, JSValue self, string key, JSValue value)
    {
        var cache = State(rt).Cache(self);
        try
        {
            rt.Vm.Set(cache, key, value);
        }
        finally
        {
            rt.Vm.Free(cache);
        }
    }

    // ---- the address object ------------------------------------------------------------------------------------------

    // An address's fields as own enumerable accessors, then its String method (bound, as goja's method values are).
    static void DecorateAddress(JsRuntime rt, JSValue obj, object value)
    {
        var vm = rt.Vm;
        var st = State(rt);
        foreach (var name in (string[])["name", "address"])
        {
            var (get, set) = st.Accessor("address." + name);
            vm.DefineAccessor(obj, name, get, set, enumerable: true, configurable: false);
        }
        var r = (AddressRef)value;
        vm.Define(obj, "string", vm.NewFunction("string", 0, (v, _, _) => v.NewString(r.Value.ToString())));
    }

    // ---- the mail client object ------------------------------------------------------------------------------------

    // An SMTP client's fields (mailer.SMTPClient's; sendmail has none) as own enumerable accessors, then its methods.
    static void DecorateClient(JsRuntime rt, JSValue obj, object value)
    {
        var vm = rt.Vm;
        var client = (MailClient)value;
        if (client.Smtp is not null)
        {
            var st = State(rt);
            foreach (var (js, _) in SmtpFields)
            {
                var (get, set) = st.Accessor("smtp." + js);
                vm.DefineAccessor(obj, js, get, set, enumerable: true, configurable: false);
            }
        }
        vm.Define(obj, "onSend", vm.NewFunction("onSend", 0, (v, _, _) => v.ToJs(HookBinds.HookRef.Of("onSend", client.OnSend()))));
        vm.Define(obj, "send", vm.NewFunction("send", 1, (v, _, args) => Send(v, client, JsVm.Arg(args, 0))));
    }

    // Mailer.Send(*Message): a message itself, nullish for none (the hooks get none, and sending it panics), or any
    // other object converted into a new message.
    static JSValue Send(JsVm vm, MailClient client, JSValue arg)
    {
        MailMessage? message;
        if (arg.IsNullish) message = null;
        else if (vm.GetHost(arg) is MailMessage m) message = m;
        else if (arg.IsObject)
        {
            message = NewMessage();
            if (MessageInto(vm, arg, message, exported: false) is { } error) throw Param(0, error);
        }
        else throw Param(0, "could not convert " + SecurityBinds.GoString(vm, arg) + " to mailer.Message");
        CoreBinds.Wait(client.SendMessageOrNilAsync(message));
        return JSValue.Undefined;
    }

    static JSValue GetSmtpField(JsVm vm, JSValue self, string name)
    {
        if (vm.GetHost(self) is not MailClient { Smtp: { } s }) return JSValue.Undefined;
        return name switch
        {
            "tls" => JSValue.Bool(s.Tls),
            "port" => JSValue.Number(s.Port),
            "host" => vm.NewString(s.Host),
            "username" => vm.NewString(s.Username),
            "password" => vm.NewString(s.Password),
            "authMethod" => vm.NewString(s.AuthMethod),
            _ => vm.NewString(s.LocalName),
        };
    }

    static void SetSmtpField(JsVm vm, JSValue self, string name, JSValue v)
    {
        if (vm.GetHost(self) is not MailClient { Smtp: { } s }) return;
        switch (name)
        {
            case "tls": s.Tls = vm.ToBoolean(v); break;
            case "port": s.Port = JsConvert.Int(vm, v); break;
            case "host": s.Host = Str(vm, v, exported: false); break;
            case "username": s.Username = Str(vm, v, exported: false); break;
            case "password": s.Password = Str(vm, v, exported: false); break;
            case "authMethod": s.AuthMethod = Str(vm, v, exported: false); break;
            default: s.LocalName = Str(vm, v, exported: false); break;
        }
    }

    // ---- slices: a Proxy over an array -------------------------------------------------------------------------------

    // A slice field's object: a Proxy over an empty array that stands for the slice (Array.isArray holds and the
    // array methods work through the traps), as goja's objectGoSliceReflect.
    static JSValue NewListView(JsRuntime rt, AddressList list)
    {
        var vm = rt.Vm;
        var target = vm.NewArray();
        try
        {
            vm.SetGoValue(target, list, configurable: true);
            return vm.NewProxy(target, State(rt).ListHandler);
        }
        finally
        {
            vm.Free(target);
        }
    }

    static AddressList ListOfTarget(JsVm vm, JSValue target) =>
        vm.GetGoValue(target) as AddressList ?? throw new JsErrorException(JsErrorKind.TypeError, "not a Go slice");

    // A property key: an array index (canonical, below 2^32 - 1), another string, or a symbol (name null).
    internal static (long Index, string? Name) Key(JsVm vm, JSValue key)
    {
        if (!key.IsString) return (-1, null);
        var name = vm.ToNetString(key);
        return (ArrayIndex(name), name);
    }

    static long ArrayIndex(string s)
    {
        if (s.Length is 0 or > 10 || (s.Length > 1 && s[0] == '0')) return -1;
        long n = 0;
        foreach (var ch in s)
        {
            if (ch is < '0' or > '9') return -1;
            n = n * 10 + (ch - '0');
        }
        return n < uint.MaxValue ? n : -1;
    }

    // The element's address object, cached on the slice's object until the element is replaced (owned).
    static JSValue ElementView(JsRuntime rt, JSValue target, AddressList list, int index) =>
        Cached(rt, target, index.ToString(System.Globalization.CultureInfo.InvariantCulture), () => rt.Vm.ToJs(new AddressRef(list, index)));

    // The cached element objects at index and after it get a copy of their value and are forgotten (goja's
    // valueCache.shrink).
    static void DetachFrom(JsRuntime rt, JSValue target, int from, int to)
    {
        if (from >= to) return;
        var vm = rt.Vm;
        var cache = State(rt).Cache(target);
        try
        {
            for (var i = from; i < to; i++)
            {
                var key = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var cached = vm.Get(cache, key);
                try
                {
                    if (vm.GetHost(cached) is not AddressRef r) continue;
                    r.Detach();
                    vm.Delete(cache, key);
                }
                finally
                {
                    vm.Free(cached);
                }
            }
        }
        finally
        {
            vm.Free(cache);
        }
    }

    static void Resize(JsRuntime rt, JSValue target, AddressList list, long length)
    {
        var items = list.Items;
        var n = SliceLength(length);
        if (n > items.Count)
        {
            while (items.Count < n) items.Add(new("", ""));
        }
        else if (n < items.Count)
        {
            DetachFrom(rt, target, n, items.Count);
            items.RemoveRange(n, items.Count - n);
        }
    }

    // slice.length = v: ToUint32(v) must be v (a RangeError otherwise, in any mode); the slice grows with zero
    // addresses or shrinks.
    static void SetLength(JsRuntime rt, JSValue target, AddressList list, JSValue v)
    {
        var d = rt.Vm.ToNumber(v);
        if (!(d >= 0 && d <= uint.MaxValue && d == Math.Floor(d))) throw new JsErrorException(JsErrorKind.RangeError, "Invalid array length");
        Resize(rt, target, list, (long)d);
    }

    // slice[index] = v: the slice grows to hold it; the element's cached object gets a copy of the old value, then the
    // value is converted into the element (objectGoArrayReflect._putIdx).
    static void SetElement(JsRuntime rt, JSValue target, AddressList list, long index, JSValue v)
    {
        var vm = rt.Vm;
        if (index >= list.Items.Count) Resize(rt, target, list, index + 1);
        var i = (int)index;
        var key = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var cache = State(rt).Cache(target);
        var cached = vm.Get(cache, key);
        try
        {
            var r = vm.GetHost(cached) as AddressRef;
            r?.Detach();
            var error = ToAddress(vm, v, list.Items.Count > i ? list.Items[i] : new("", ""), exported: false, out var a);
            if (error is null)
            {
                if (i >= list.Items.Count) Resize(rt, target, list, i + 1);
                list.Items[i] = a;
                if (r is not null) vm.Delete(cache, key);
            }
            else
            {
                r?.Attach(list, i);
                Fail(vm, "Go type conversion error: " + error);
            }
        }
        finally
        {
            vm.Free(cached);
            vm.Free(cache);
        }
    }

    static JSValue ListGet(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var target = JsVm.Arg(args, 0);
        var (index, name) = Key(vm, JsVm.Arg(args, 1));
        if (name is not null)
        {
            var list = ListOfTarget(vm, target);
            if (name == "length") return JSValue.Int32(list.Items.Count);
            if (index >= 0) return index < list.Items.Count ? ElementView(JsRuntime.Of(vm), target, list, (int)index) : JSValue.Undefined;
        }
        return State(JsRuntime.Of(vm)).Reflect(vm, "get", args);
    }

    static JSValue ListSet(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var target = JsVm.Arg(args, 0);
        var (index, name) = Key(vm, JsVm.Arg(args, 1));
        if (name is null) return State(JsRuntime.Of(vm)).Reflect(vm, "set", args);
        var list = ListOfTarget(vm, target);
        var value = JsVm.Arg(args, 2);
        if (name == "length") SetLength(JsRuntime.Of(vm), target, list, value);
        else if (index >= 0) SetElement(JsRuntime.Of(vm), target, list, index, value);
        else if (vm.CallerThrows) throw new JsErrorException(JsErrorKind.TypeError, "Can't set property '" + name + "' on Go slice");
        return JSValue.Bool(true);
    }

    static JSValue ListHas(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (index, name) = Key(vm, JsVm.Arg(args, 1));
        if (name == "length") return JSValue.Bool(true);
        if (index >= 0) return JSValue.Bool(index < ListOfTarget(vm, JsVm.Arg(args, 0)).Items.Count);
        return State(JsRuntime.Of(vm)).Reflect(vm, "has", args);
    }

    // delete slice[index]: the element's cached object gets a copy, and the element becomes the zero address.
    static JSValue ListDelete(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var target = JsVm.Arg(args, 0);
        var (index, name) = Key(vm, JsVm.Arg(args, 1));
        if (name == "length") return JSValue.Bool(false);
        if (index < 0) return State(JsRuntime.Of(vm)).Reflect(vm, "deleteProperty", args);
        var list = ListOfTarget(vm, target);
        if (index < list.Items.Count)
        {
            DetachFrom(JsRuntime.Of(vm), target, (int)index, (int)index + 1);
            list.Items[(int)index] = new("", "");
        }
        return JSValue.Bool(true);
    }

    static JSValue ListOwnKeys(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var count = ListOfTarget(vm, JsVm.Arg(args, 0)).Items.Count;
        var keys = vm.NewArray();
        try
        {
            for (var i = 0; i < count; i++) vm.SetIndex(keys, (uint)i, vm.NewString(i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            vm.SetIndex(keys, (uint)count, vm.NewString("length"));
            return keys;
        }
        catch
        {
            vm.Free(keys);
            throw;
        }
    }

    static JSValue ListGetOwnProperty(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var target = JsVm.Arg(args, 0);
        var (index, name) = Key(vm, JsVm.Arg(args, 1));
        if (name is not null)
        {
            var list = ListOfTarget(vm, target);
            // the target array's own length is non-configurable and writable, which allows reporting another value
            if (name == "length") return Descriptor(vm, JSValue.Int32(list.Items.Count), enumerable: false, configurable: false);
            if (index >= 0)
                return index < list.Items.Count
                    ? Descriptor(vm, ElementView(JsRuntime.Of(vm), target, list, (int)index), enumerable: true, configurable: true)
                    : JSValue.Undefined;
        }
        return State(JsRuntime.Of(vm)).Reflect(vm, "getOwnPropertyDescriptor", args);
    }

    // Object.defineProperty(slice, index or "length", { value }) sets it as an assignment does (goja's
    // defineOwnPropertyIdx); an accessor can't be defined there.
    static JSValue ListDefine(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var target = JsVm.Arg(args, 0);
        var (index, name) = Key(vm, JsVm.Arg(args, 1));
        if (name is null || (name != "length" && index < 0)) return State(JsRuntime.Of(vm)).Reflect(vm, "defineProperty", args);
        var descriptor = JsVm.Arg(args, 2);
        if (!descriptor.IsObject) return JSValue.Bool(true);
        if (!vm.Has(descriptor, "value")) return JSValue.Bool(!vm.Has(descriptor, "get") && !vm.Has(descriptor, "set"));
        var value = vm.Get(descriptor, "value");
        try
        {
            var list = ListOfTarget(vm, target);
            if (name == "length") SetLength(JsRuntime.Of(vm), target, list, value);
            else SetElement(JsRuntime.Of(vm), target, list, index, value);
        }
        finally
        {
            vm.Free(value);
        }
        return JSValue.Bool(true);
    }

    // A property descriptor object (owned); takes value.
    internal static JSValue Descriptor(JsVm vm, JSValue value, bool enumerable, bool configurable)
    {
        var d = vm.NewObject();
        try
        {
            vm.Define(d, "value", value);
            vm.Define(d, "writable", JSValue.Bool(true));
            vm.Define(d, "enumerable", JSValue.Bool(enumerable));
            vm.Define(d, "configurable", JSValue.Bool(configurable));
            return d;
        }
        catch
        {
            vm.Free(d);
            throw;
        }
    }

    // ---- maps: a Proxy over an object --------------------------------------------------------------------------------

    // A map field's object: a Proxy over an empty object that stands for the map (Go's map is a reference, so every
    // read of the field gives a new object for the same map, as goja's objectGoMapReflect).
    internal static JSValue NewMapView(JsRuntime rt, System.Collections.IDictionary map)
    {
        var vm = rt.Vm;
        var target = vm.NewObject();
        try
        {
            vm.SetGoValue(target, map, configurable: true);
            return vm.NewProxy(target, State(rt).MapHandler);
        }
        finally
        {
            vm.Free(target);
        }
    }

    static System.Collections.IDictionary MapOfTarget(JsVm vm, JSValue target) =>
        vm.GetGoValue(target) as System.Collections.IDictionary ?? throw new JsErrorException(JsErrorKind.TypeError, "not a Go map");

    static JSValue MapGet(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (_, name) = Key(vm, JsVm.Arg(args, 1));
        if (name is not null)
        {
            var map = MapOfTarget(vm, JsVm.Arg(args, 0));
            if (map.Contains(name)) return MapValue(vm, map, name);
        }
        return State(JsRuntime.Of(vm)).Reflect(vm, "get", args);
    }

    // map[key]: the nested containers of a map[string]any are live too, as goja's are
    static JSValue MapValue(JsVm vm, System.Collections.IDictionary map, string key) =>
        map is Dictionary<string, object?> any ? LiveViews.ToJs(vm, any[key]) : vm.ToJs(map[key]);

    // map[key] = v: a header's value as a string; any value as goja exports it for a map[string]any; an attachment's
    // nullish (none) or a reader, else goja's "map value conversion error".
    static void MapPut(JsVm vm, System.Collections.IDictionary map, string key, JSValue v)
    {
        if (map is Dictionary<string, string> headers)
        {
            headers[key] = Str(vm, v, exported: false);
            return;
        }
        if (map is Dictionary<string, object?> any)
        {
            any[key] = JsConvert.Export(vm, v);
            return;
        }
        if (ToReader(vm, v, out var reader) is { } error)
        {
            Fail(vm, "map value conversion error: " + error);
            return;
        }
        ((Dictionary<string, Stream>)map)[key] = reader!;
    }

    static JSValue MapSet(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (_, name) = Key(vm, JsVm.Arg(args, 1));
        if (name is null) return State(JsRuntime.Of(vm)).Reflect(vm, "set", args);
        MapPut(vm, MapOfTarget(vm, JsVm.Arg(args, 0)), name, JsVm.Arg(args, 2));
        return JSValue.Bool(true);
    }

    static JSValue MapHas(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (_, name) = Key(vm, JsVm.Arg(args, 1));
        if (name is not null && MapOfTarget(vm, JsVm.Arg(args, 0)).Contains(name)) return JSValue.Bool(true);
        return State(JsRuntime.Of(vm)).Reflect(vm, "has", args);
    }

    static JSValue MapDelete(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (_, name) = Key(vm, JsVm.Arg(args, 1));
        if (name is null) return State(JsRuntime.Of(vm)).Reflect(vm, "deleteProperty", args);
        MapOfTarget(vm, JsVm.Arg(args, 0)).Remove(name);
        return JSValue.Bool(true);
    }

    static JSValue MapOwnKeys(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var map = MapOfTarget(vm, JsVm.Arg(args, 0));
        var keys = vm.NewArray();
        try
        {
            uint i = 0;
            foreach (var key in map.Keys) vm.SetIndex(keys, i++, vm.NewString((string)key));
            return keys;
        }
        catch
        {
            vm.Free(keys);
            throw;
        }
    }

    static JSValue MapGetOwnProperty(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (_, name) = Key(vm, JsVm.Arg(args, 1));
        if (name is not null)
        {
            var map = MapOfTarget(vm, JsVm.Arg(args, 0));
            if (map.Contains(name)) return Descriptor(vm, MapValue(vm, map, name), enumerable: true, configurable: true);
        }
        return State(JsRuntime.Of(vm)).Reflect(vm, "getOwnPropertyDescriptor", args);
    }

    static JSValue MapDefine(JsVm vm, ReadOnlySpan<JSValue> args)
    {
        var (_, name) = Key(vm, JsVm.Arg(args, 1));
        var descriptor = JsVm.Arg(args, 2);
        if (name is null || !descriptor.IsObject || !vm.Has(descriptor, "value")) return State(JsRuntime.Of(vm)).Reflect(vm, "defineProperty", args);
        var value = vm.Get(descriptor, "value");
        try
        {
            MapPut(vm, MapOfTarget(vm, JsVm.Arg(args, 0)), name, value);
        }
        finally
        {
            vm.Free(value);
        }
        return JSValue.Bool(true);
    }

    // ---- what each VM keeps ------------------------------------------------------------------------------------------

    /// <summary>A Proxy trap: the VM and the trap's arguments.</summary>
    internal delegate JSValue Trap(JsVm vm, ReadOnlySpan<JSValue> args);

    /// <summary>A Proxy handler object with these traps (owned).</summary>
    internal static JSValue NewHandler(JsVm vm, Trap get, Trap set, Trap has, Trap delete, Trap ownKeys, Trap getOwn, Trap define) =>
        VmState.Handler(vm, get, set, has, delete, ownKeys, getOwn, define);

    /// <summary>JavaScript's own Reflect function of that name with a trap's arguments (owned).</summary>
    internal static JSValue Reflect(JsVm vm, string name, ReadOnlySpan<JSValue> args) => State(JsRuntime.Of(vm)).Reflect(vm, name, args);

    static VmState State(JsRuntime rt) => rt.Item("mails", () => new VmState(rt.Vm));

    // The helpers made once per VM: the cache of each object's field objects (a WeakMap), the iterator check, the
    // Reflect functions the traps fall back to, the two Proxy handlers and the shared field accessors.
    sealed class VmState : IDisposable
    {
        readonly JsVm _vm;
        readonly JSValue _helpers, _cache;
        readonly Dictionary<string, JSValue> _reflect = new(StringComparer.Ordinal);
        readonly Dictionary<string, (JSValue Get, JSValue Set)> _accessors = new(StringComparer.Ordinal);

        public JSValue Values { get; }
        public JSValue ListHandler { get; }
        public JSValue MapHandler { get; }

        public VmState(JsVm vm)
        {
            _vm = vm;
            _helpers = vm.Eval("""
                (function () {
                  const caches = new WeakMap();
                  return {
                    // the objects a struct or slice object gives out, by field name or index
                    cache(obj) {
                      let c = caches.get(obj);
                      if (c === undefined) {
                        c = Object.create(null);
                        caches.set(obj, c);
                      }
                      return c;
                    },
                    // goja's exportToArrayOrSlice: an object with an iterator of its own is read through it
                    values(v) {
                      const it = v[Symbol.iterator];
                      return it === undefined || it === Array.prototype[Symbol.iterator] ? v : Array.from(v);
                    },
                    reflect: Reflect,
                  };
                })()
                """, "<smrutibase>");
            _cache = vm.Get(_helpers, "cache");
            Values = vm.Get(_helpers, "values");
            var reflect = vm.Get(_helpers, "reflect");
            try
            {
                foreach (var name in (string[])["get", "set", "has", "deleteProperty", "getOwnPropertyDescriptor", "defineProperty"])
                    _reflect[name] = vm.Get(reflect, name);
            }
            finally
            {
                vm.Free(reflect);
            }
            ListHandler = Handler(vm, ListGet, ListSet, ListHas, ListDelete, ListOwnKeys, ListGetOwnProperty, ListDefine);
            MapHandler = Handler(vm, MapGet, MapSet, MapHas, MapDelete, MapOwnKeys, MapGetOwnProperty, MapDefine);
        }

        public static JSValue Handler(JsVm vm, Trap get, Trap set, Trap has, Trap delete, Trap ownKeys, Trap getOwn, Trap define)
        {
            var h = vm.NewObject();
            try
            {
                Add("get", 3, get);
                Add("set", 4, set);
                Add("has", 2, has);
                Add("deleteProperty", 2, delete);
                Add("ownKeys", 1, ownKeys);
                Add("getOwnPropertyDescriptor", 2, getOwn);
                Add("defineProperty", 3, define);
                return h;
            }
            catch
            {
                vm.Free(h);
                throw;
            }

            void Add(string name, int length, Trap trap) => vm.Define(h, name, vm.NewFunction(name, length, (v, _, args) => trap(v, args)));
        }

        /// <summary>The cache object of <paramref name="obj"/>'s field objects (owned).</summary>
        public JSValue Cache(JSValue obj) => _vm.Call(_cache, JSValue.Undefined, obj);

        /// <summary>Reflect's function of that name called with the trap's arguments (owned).</summary>
        public JSValue Reflect(JsVm vm, string name, ReadOnlySpan<JSValue> args) => vm.Call(_reflect[name], JSValue.Undefined, args);

        /// <summary>The getter and setter shared by every object with this field ("message.to", "address.name", "smtp.port").</summary>
        public (JSValue Get, JSValue Set) Accessor(string key)
        {
            if (_accessors.TryGetValue(key, out var pair)) return pair;
            var dot = key.IndexOf('.');
            var (kind, name) = (key[..dot], key[(dot + 1)..]);
            JsHostFunction getter, setter;
            switch (kind)
            {
                case "message":
                {
                    var f = (MailField)Array.FindIndex(Fields, x => x.Js == name);
                    getter = (v, th, _) => GetMessageField(v, th, f);
                    setter = (v, th, args) =>
                    {
                        SetMessageField(v, th, f, JsVm.Arg(args, 0));
                        return JSValue.Undefined;
                    };
                    break;
                }
                case "address":
                    getter = (v, th, _) => v.GetHost(th) is AddressRef r ? v.NewString(name == "name" ? r.Value.Name : r.Value.Address) : JSValue.Undefined;
                    setter = (v, th, args) =>
                    {
                        if (v.GetHost(th) is AddressRef r)
                        {
                            var s = Str(v, JsVm.Arg(args, 0), exported: false);
                            r.Value = name == "name" ? r.Value with { Name = s } : r.Value with { Address = s };
                        }
                        return JSValue.Undefined;
                    };
                    break;
                default:
                    getter = (v, th, _) => GetSmtpField(v, th, name);
                    setter = (v, th, args) =>
                    {
                        SetSmtpField(v, th, name, JsVm.Arg(args, 0));
                        return JSValue.Undefined;
                    };
                    break;
            }
            var get = _vm.NewFunction("get " + name, 0, getter);
            JSValue set;
            try
            {
                set = _vm.NewFunction("set " + name, 1, setter);
            }
            catch
            {
                _vm.Free(get);
                throw;
            }
            _accessors[key] = (get, set);
            return (get, set);
        }

        public void Dispose()
        {
            foreach (var (get, set) in _accessors.Values)
            {
                _vm.Free(get);
                _vm.Free(set);
            }
            _accessors.Clear();
            foreach (var f in _reflect.Values) _vm.Free(f);
            _reflect.Clear();
            _vm.Free(ListHandler);
            _vm.Free(MapHandler);
            _vm.Free(Values);
            _vm.Free(_cache);
            _vm.Free(_helpers);
        }
    }
}

/// <summary>mailer.Message's fields, in the struct's order.</summary>
internal enum MailField { From, To, Bcc, Cc, Subject, Html, Text, Headers, Attachments, InlineAttachments }

/// <summary>
/// Where an address object's value lives (goja's reflect.Value of a struct field or slice element): a message's From,
/// an element of a slice object, or a copy of its own once the field or element was replaced or removed (goja's
/// copyReflectValueWrapper).
/// </summary>
internal sealed class AddressRef : IGoJsonMarshaler
{
    MailMessage? _message;
    AddressList? _list;
    int _index;
    MailAddress _own = new("", "");

    public AddressRef(MailMessage message) => _message = message;

    public AddressRef(AddressList list, int index)
    {
        _list = list;
        _index = index;
    }

    public MailAddress Value
    {
        get
        {
            MailAddress a;
            if (_message is not null) a = _message.From;
            else if (_list is not null) a = _index < _list.Items.Count ? _list.Items[_index] : default;
            else a = _own;
            return new(a.Address ?? "", a.Name ?? "");
        }
        set
        {
            if (_message is not null) _message.From = value;
            else if (_list is not null && _index < _list.Items.Count) _list.Items[_index] = value;
            else _own = value;
        }
    }

    /// <summary>Keeps a copy of the current value from now on.</summary>
    public void Detach()
    {
        _own = Value;
        _message = null;
        _list = null;
    }

    public void Attach(MailMessage message)
    {
        _message = message;
        _list = null;
    }

    public void Attach(AddressList list, int index)
    {
        _message = null;
        _list = list;
        _index = index;
    }

    public string MarshalGoJson() => MailJson.Address(Value);
}

/// <summary>
/// Where a slice object's addresses live: a message's To, Cc or Bcc, or a copy of its own once the field was replaced
/// (the element objects it gave out follow it).
/// </summary>
internal sealed class AddressList : IGoJsonMarshaler
{
    MailMessage? _message;
    MailField _field;
    List<MailAddress> _own = [];

    public AddressList(MailMessage message, MailField field)
    {
        _message = message;
        _field = field;
    }

    public List<MailAddress> Items => _message is null ? _own : MailBinds.ListOf(_message, _field);

    /// <summary>Keeps a copy of the current addresses from now on.</summary>
    public void Detach()
    {
        _own = [.. Items];
        _message = null;
    }

    public void Attach(MailMessage message, MailField field)
    {
        _message = message;
        _field = field;
    }

    public string MarshalGoJson() => MailJson.List(Items);
}
