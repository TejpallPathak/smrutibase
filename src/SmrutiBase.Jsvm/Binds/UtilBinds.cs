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
        // unmarshal(data, dst): Go's json.Marshal(data), then json.Unmarshal into &dst. A model (record, collection,
        // settings, field, fields list) is decoded in place; anything else (a plain JS object) only changes Go's local
        // copy, so the JS value stays as it was.
        rt.SetFunction("unmarshal", 2, (vm, _, args) =>
        {
            Unmarshal(JsConvert.Export(vm, JsVm.Arg(args, 0)), JsConvert.Export(vm, JsVm.Arg(args, 1)));
            return JSValue.Undefined;
        });
    }

    /// <summary>Go's json.Unmarshal of a JSON text into a value from JavaScript, as <c>record.unmarshalJSONField</c> uses it.</summary>
    internal static void UnmarshalText(string text, object? dst)
    {
        if (dst is IJsProxy proxy) dst = proxy.Target;
        var data = System.Text.Encoding.UTF8.GetBytes(text);
        // the syntax errors have jsontext's words; the type is checked by the value's own decoding
        object? any = null;
        if (GoJsonText.Unmarshal(data, !text.AsSpan().TrimStart().StartsWith("["), "map[string]interface {}", ref any) is { } error
            && error.StartsWith("jsontext:", StringComparison.Ordinal))
            throw new GoError(error);
        var json = JsonDocument.Parse(data, GoDepth).RootElement;
        if (dst is DbxStruct) RequestBinds.DecodeJson(dst, json, exact: true);
        else UnmarshalJson(json, dst);
    }

    internal static void Unmarshal(object? data, object? dst)
    {
        if (dst is IJsProxy proxy) dst = proxy.Target;
        UnmarshalJson(GoValueJson(data, out var error) ?? throw new GoError(error!), dst);
    }

    static void UnmarshalJson(JsonElement json, object? dst)
    {
        if (json.ValueKind == JsonValueKind.Null) return; // null leaves a pointer's target as it is
        switch (dst)
        {
            case Collection c:
                CollectionBinds.Unmarshal(c, json);
                break;
            case Rec r: // Record's UnmarshalJSON: the data loaded as Load does
                if (GoCast.Plain(json) is not Dictionary<string, object?> map)
                    throw new GoError("json: cannot unmarshal " + JsonKind(json) + " into Go value of type map[string]interface {}");
                r.Load(map);
                break;
            case AppSettings s:
                try
                {
                    SettingsJson.Merge(s, json);
                }
                catch (SettingsJson.LoadException)
                {
                    throw new GoError("json: cannot unmarshal " + JsonKind(json) + " into Go value of type core.Settings");
                }
                break;
            case Field f:
                MergeField(f, json);
                break;
            case List<Field> list:
                if (json.ValueKind != JsonValueKind.Array)
                    throw new GoError("json: cannot unmarshal " + JsonKind(json) + " into Go value of type []core.fieldWithType");
                var fields = CollectionBinds.FieldsFromJson(json);
                list.Clear();
                foreach (var field in fields) CollectionBinds.Add(list, -1, field);
                break;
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
        return text is null ? null : JsonDocument.Parse(text, GoDepth).RootElement.Clone();
    }

    static readonly JsonDocumentOptions GoDepth = new() { MaxDepth = 10000 };

    // What Go holds for a bound value, applied by the JSON writer to each value it meets (nested ones too, without
    // recursion, so a deep or cyclic value from JavaScript ends with Go's depth or cycle error).
    static object? GoValue(object? v) => v switch
    {
        IJsProxy p => p.Target,
        Field f => Json.Parse(CollectionBinds.FieldJson(f)).RootElement.Clone(),
        List<Field> fields => Json.Parse(CollectionBinds.MarshalFields(fields)).RootElement.Clone(),
        _ => v,
    };

    static string JsonKind(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        _ => "bool",
    };

    // json.Unmarshal into a field's struct: the keys given replace their values, the rest stay.
    static void MergeField(Field f, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
            throw new GoError("json: cannot unmarshal " + JsonKind(data) + " into Go value of type core.Field");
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
