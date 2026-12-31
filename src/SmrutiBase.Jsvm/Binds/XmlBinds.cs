using System.Globalization;
using SmrutiBase.GoHttp;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// Go's xml.Unmarshal of a request body into a DynamicModel, for <c>e.bindBody</c>: the root's children set the fields
/// with their Go names (the model's keys with an upper-case first letter), because PocketBase gives them no xml tag.
/// </summary>
internal static class XmlBinds
{
    const int MaxDepth = 10000;

    public static void Decode(byte[] body, object? dst)
    {
        if (dst is not (DbxStruct or Rec)) throw new GoNetError("non-pointer passed to Unmarshal");
        var xml = new GoXmlReader(body);
        while (xml.Next().Kind != GoXmlToken.Kinds.Start)
        {
        }
        if (dst is DbxStruct s) Struct(xml, s, 0);
        else Skip(xml); // a record's data isn't in exported fields
    }

    static void Struct(GoXmlReader xml, DbxStruct s, int depth)
    {
        if (depth > MaxDepth) throw new GoNetError("exceeded max depth");
        while (true)
        {
            var token = xml.Next();
            if (token.Kind == GoXmlToken.Kinds.End) return;
            if (token.Kind != GoXmlToken.Kinds.Start) continue;
            var i = Array.FindIndex(s.Shape.Fields, f => f.GoName == token.Text);
            if (i < 0) Skip(xml);
            else Element(xml, s.Shape.Fields[i].Type, s.Values[i], v => s.Values[i] = v, depth + 1);
        }
    }

    // Decoder.unmarshal of one element into a value of the type t; what was set stays set when an error follows
    static void Element(GoXmlReader xml, DbxType t, object? existing, Action<object?> set, int depth)
    {
        switch (t.Kind)
        {
            case GoKind.Struct when t.Shape is { } shape:
                var nested = existing as DbxStruct ?? DbxStruct.Zero(shape);
                set(nested);
                Struct(xml, nested, depth);
                return;
            case GoKind.Ptr when t.Elem is { Kind: GoKind.Struct or GoKind.Slice } el:
                Element(xml, el, existing, set, depth);
                return;
            case GoKind.Ptr when t.Elem is { } el:
                var pointer = existing as GoPtr ?? new GoPtr(el, el.Zero());
                set(pointer);
                Element(xml, el, pointer.Value, v => pointer.Value = v, depth);
                return;
            case GoKind.Interface:
                Skip(xml);
                return;
            case GoKind.JsonArray:
                var array = new List<object?>((existing as GoJsonArray)?.Items ?? []) { null };
                Skip(xml);
                set(new GoJsonArray(array));
                return;
            case GoKind.Slice when t.Elem is { } el:
                void Append(object? v)
                {
                    if (existing is GoSlice g) set(new GoSlice(el) { Items = [.. g.Items, v] });
                    else set(new List<object?>(existing as List<object?> ?? []) { v });
                }
                if (el.Kind != GoKind.Interface) Element(xml, el, el.Zero(), Append, depth);
                else
                {
                    Skip(xml);
                    Append(null);
                }
                return;
            case GoKind.DateTime or GoKind.GeoPoint: // a struct to encoding/xml, whose only field it can't see; a point's have no names there
                Skip(xml);
                return;
            case GoKind.Time:
                var time = Text(xml);
                set(t.Zero()); // UnmarshalText leaves the zero time when the text is none
                set(TimeBinds.ParseText(time));
                return;
            case GoKind.String or GoKind.Bool or GoKind.Int64 or GoKind.Float64:
                set(Scalar(t, Text(xml)));
                return;
            default:
                throw new GoNetError("unknown type " + t.Name);
        }
    }

    // the text of an element without that of the elements in it
    static string Text(GoXmlReader xml)
    {
        var text = "";
        while (true)
        {
            var token = xml.Next();
            switch (token.Kind)
            {
                case GoXmlToken.Kinds.End: return text;
                case GoXmlToken.Kinds.Start: Skip(xml); break;
                case GoXmlToken.Kinds.Text: text += token.Text; break;
            }
        }
    }

    static object? Scalar(DbxType t, string text)
    {
        if (t.Kind == GoKind.String) return text;
        if (text.Length == 0) return t.Zero();
        var trimmed = text.Trim();
        string Failed(string function, bool range) => "strconv." + function + ": parsing " + Payload.GoQuote(trimmed) + (range ? ": value out of range" : ": invalid syntax");
        switch (t.Kind)
        {
            case GoKind.Bool:
                return GoCast.ParseBool(trimmed) ?? throw new GoNetError(Failed("ParseBool", false));
            case GoKind.Float64:
                var d = GoCast.ParseFloat(trimmed, out var outOfRange);
                return d is { } number && !outOfRange ? number : throw new GoNetError(Failed("ParseFloat", outOfRange));
            default:
                if (long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) return n;
                var digits = trimmed.AsSpan(trimmed.StartsWith('-') || trimmed.StartsWith('+') ? 1 : 0);
                throw new GoNetError(Failed("ParseInt", digits.Length > 0 && !digits.ContainsAnyExceptInRange('0', '9')));
        }
    }

    // Decoder.Skip: the rest of the element just started
    static void Skip(GoXmlReader xml)
    {
        for (var depth = 1; depth > 0;)
        {
            var kind = xml.Next().Kind;
            if (kind == GoXmlToken.Kinds.Start) depth++;
            else if (kind == GoXmlToken.Kinds.End) depth--;
        }
    }
}
