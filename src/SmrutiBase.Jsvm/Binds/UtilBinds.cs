using System.Text.Json;
using System.Text.Json.Nodes;
using SmrutiBase.Jsvm.QuickJs;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// The helper of PocketBase's BindCore that every VM has (B9 phase 2 step 3): <c>unmarshal(data, dst)</c>. <c>$os</c>
/// and <c>$filepath</c> are in <see cref="OsBinds"/>.
/// </summary>
internal static class UtilBinds
{
    public static void Bind(JsRuntime rt)
    {
        // unmarshal(data, dst): Go's json.Marshal(data), then json.Unmarshal into &dst. A model (a record, a DynamicModel,
        // an arrayOf, a collection, a field, the settings, a part of one) is decoded in place; anything else (a plain JS
        // object) only changes Go's local copy, so the JS value stays as it was.
        rt.SetFunction("unmarshal", 2, (vm, self, args) =>
        {
            var data = JsConvert.ExportMarkingFunctions(vm, JsVm.Arg(args, 0));
            return DbxBinds.Fill(new JsCall(vm, self, args), 1, dst => Unmarshal(vm, data, dst));
        });
    }

    /// <summary>Go's json.Unmarshal of a JSON text into a value from JavaScript, as <c>record.unmarshalJSONField</c> uses it.</summary>
    internal static void UnmarshalText(JsVm vm, string text, object? dst)
    {
        if (dst is IJsProxy proxy) dst = proxy.Target;
        var data = System.Text.Encoding.UTF8.GetBytes(text);
        // the syntax errors have jsontext's words; the type is checked by the value's own decoding
        object? any = null;
        if (GoJsonText.Unmarshal(data, !text.AsSpan().TrimStart().StartsWith("["), "map[string]interface {}", ref any) is { } error
            && error.StartsWith("jsontext:", StringComparison.Ordinal))
            throw new GoError(error);
        var json = Json.Parse(data).RootElement;
        UnmarshalJson(vm, json, dst);
    }

    static void Unmarshal(JsVm vm, object? data, object? dst)
    {
        if (dst is IJsProxy proxy) dst = proxy.Target;
        UnmarshalJson(vm, GoValueJson(data, out var error) ?? throw new GoError(error!), dst);
    }

    // The Go structs inside the settings and a collection
    static GoShape? PartForm(object? part) => part switch
    {
        SmtpSettings => SettingsApi.SettingsForm["smtp"],
        S3Settings => SettingsApi.SettingsForm["s3"],
        BackupsSettings => SettingsApi.SettingsForm["backups"],
        MetaSettings => SettingsApi.SettingsForm["meta"],
        RateLimitsSettings => SettingsApi.SettingsForm["rateLimits"],
        RateLimitRule => SettingsApi.SettingsForm["rateLimits"]["rules"].Element,
        TrustedProxySettings => SettingsApi.SettingsForm["trustedProxy"],
        BatchSettings => SettingsApi.SettingsForm["batch"],
        LogsSettings => SettingsApi.SettingsForm["logs"],
        CollectionBinds.PasswordAuthView => CollectionJson.CollectionForm["passwordAuth"],
        CollectionBinds.OAuth2View => CollectionJson.OAuth2Form,
        CollectionBinds.MappedFieldsView => CollectionJson.OAuth2Form["mappedFields"],
        OAuth2Provider => CollectionJson.OAuth2Form["providers"].Element,
        CollectionBinds.MfaView => CollectionJson.CollectionForm["mfa"],
        CollectionBinds.OtpView => CollectionJson.CollectionForm["otp"],
        CollectionBinds.AuthAlertView => CollectionJson.CollectionForm["authAlert"],
        TokenConfig => CollectionJson.CollectionForm["authToken"],
        EmailTemplate => CollectionJson.CollectionForm["verificationTemplate"],
        _ => null,
    };

    /// <summary>Whether Go has a pointer to the value, which a body can be decoded into: a plain JavaScript value is a copy.</summary>
    internal static bool IsModel(object? dst) =>
        dst is Collection or Rec or AppSettings or Field or List<Field> or DbxStruct or GoSlice or GoPtr or Mail.MailMessage || (dst is not null && PartForm(dst) is not null);

    /// <param name="exact">Whether names must have the same case as the fields; not so in a request's body.</param>
    internal static void UnmarshalJson(JsVm vm, JsonElement json, object? dst, bool exact = true)
    {
        if (json.ValueKind == JsonValueKind.Null) return; // null leaves a pointer's target as it is
        void Check(GoShape shape)
        {
            if (shape.Check(json, exactNames: true) is { } error) throw new GoError(error);
        }
        switch (dst)
        {
            case Collection c:
                CollectionBinds.Unmarshal(c, json);
                break;
            case Rec r: // Record's UnmarshalJSON: the data loaded as Load does
                Check(GoShape.MapAny);
                r.Load((Dictionary<string, object?>)GoCast.Plain(json)!);
                break;
            case AppSettings s:
                Check(SettingsApi.SettingsForm);
                SettingsJson.Merge(s, json);
                break;
            case Field f:
                Check(CollectionJson.FieldForm(f.Type));
                MergeField(f, json);
                break;
            case List<Field> list:
                CollectionBinds.SetFields(list, json);
                break;
            case DbxStruct model:
                RequestBinds.DecodeJson(model, json, exact);
                break;
            case GoSlice slice:
                RequestBinds.DecodeSlice(slice, json, exact);
                break;
            case GoPtr pointer:
                RequestBinds.DecodePointer(pointer, json);
                break;
            case Mail.MailMessage message:
                MailBinds.Unmarshal(message, json);
                break;
            case not null when PartForm(dst) is { } form:
                Check(form);
                var value = vm.ParseJson(json.GetRawText());
                try
                {
                    GoParts.Assign(vm, dst, value);
                }
                finally
                {
                    vm.Free(value);
                }
                break;
            // Go's any holds a copy of a plain value, which takes only data of its type; the value itself stays
            case Dictionary<string, object?>: Check(GoShape.MapAny); break;
            case List<object?>: Check(GoShape.Slice(GoShape.Any)); break;
            case string or GoInstant: Check(GoShape.String); break;
            case bool: Check(GoShape.Bool); break;
            case long: Check(GoShape.Int64); break;
            case double: Check(GoShape.Float64); break;
        }
    }

    /// <summary>
    /// Go's json.Marshal (json v2, as PocketBase's <c>unmarshal</c> uses it) of a value exported from JavaScript, read
    /// back as JSON: fields write their struct (no type), proxies their target; null with json v2's error when Go couldn't
    /// write it. The text is read back with Go's depth limit (10,000 levels), not .NET's default of 64.
    /// </summary>
    internal static JsonElement? GoValueJson(object? value, out string? error)
    {
        var text = GoJsonWriter.TryMarshal(value, CoreBinds.GoFuncType, GoValue, out error);
        return text is null ? null : Json.Parse(text).RootElement.Clone();
    }


    // What Go holds for a bound value, applied by the JSON writer to each value it meets (nested ones too, without
    // recursion, so a deep or cyclic value from JavaScript ends with Go's depth or cycle error).
    static object? GoValue(object? v) => v switch
    {
        IJsProxy p => p.Target,
        Field f => Json.Parse(CollectionBinds.FieldJson(f)).RootElement.Clone(),
        List<Field> fields => Json.Parse(CollectionBinds.MarshalFields(fields)).RootElement.Clone(),
        _ => v,
    };

    // json.Unmarshal into a field's struct: the keys given replace their values, the rest stay.
    static void MergeField(Field f, JsonElement data)
    {
        var merged = JsonNode.Parse(CollectionBinds.FieldJson(f), documentOptions: Json.DeepOptions)!.AsObject();
        foreach (var p in data.EnumerateObject())
            if (p.Name != "type") merged[p.Name] = JsonNode.Parse(p.Value.GetRawText(), documentOptions: Json.DeepOptions);
        using var doc = Json.Parse(Json.Write(merged));
        var read = Field.Read(doc.RootElement);
        read.Type = f.Type;
        CopyInto(f, read);
    }

    static void CopyInto(Field dst, Field src)
    {
        dst.Id = src.Id;
        dst.Name = src.Name;
        dst.System = src.System;
        dst.Hidden = src.Hidden;
        dst.Required = src.Required;
        dst.Presentable = src.Presentable;
        dst.PrimaryKey = src.PrimaryKey;
        dst.Protected = src.Protected;
        dst.CascadeDelete = src.CascadeDelete;
        dst.OnlyInt = src.OnlyInt;
        dst.OnCreate = src.OnCreate;
        dst.OnUpdate = src.OnUpdate;
        dst.MaxSelect = src.MaxSelect;
        dst.MinSelect = src.MinSelect;
        dst.Cost = src.Cost;
        dst.MaxSize = src.MaxSize;
        dst.Min = src.Min;
        dst.Max = src.Max;
        dst.CollectionId = src.CollectionId;
        dst.Pattern = src.Pattern;
        dst.AutogeneratePattern = src.AutogeneratePattern;
        dst.Help = src.Help;
        dst.Values = src.Values;
        dst.MimeTypes = src.MimeTypes;
        dst.Thumbs = src.Thumbs;
        dst.OnlyDomains = src.OnlyDomains;
        dst.ExceptDomains = src.ExceptDomains;
    }
}
