using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmrutiBase;

/// <summary>
/// A JSON value of a request event: the meta of a sign-in's answer, the createData of a sign-up, the body of a batch item.
/// It stays as it came until a handler reads it, a C# handler as a <see cref="JsonNode"/> and a script as Go's maps and
/// lists. Both can change in place what they got, so the value is held in the form that was read last.
/// </summary>
internal sealed class EventJson
{
    private JsonElement _raw; // undefined when there is none
    private JsonNode? _node;
    private object? _plain;
    private Form _form;

    private enum Form { Raw, Node, Plain }

    public EventJson(JsonElement raw) => _raw = raw;

    /// <summary>True until a handler read or set the value.</summary>
    public bool Untouched => _form == Form.Raw;

    public JsonNode? Node
    {
        get
        {
            if (_form == Form.Raw) _node = _raw.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(_raw.GetRawText(), documentOptions: Json.DeepOptions);
            else if (_form == Form.Plain) _node = _plain is not null && GoJsonWriter.TryMarshal(_plain) is { } json ? JsonNode.Parse(json, documentOptions: Json.DeepOptions) : null;
            (_form, _plain) = (Form.Node, null);
            return _node;
        }
        set => (_form, _node, _plain) = (Form.Node, value, null);
    }

    /// <summary>The value as a script sees it, with every number a float64, as Go decodes it.</summary>
    public object? Plain
    {
        get
        {
            if (_form == Form.Raw) _plain = _raw.ValueKind == JsonValueKind.Undefined ? null : GoCast.Plain(_raw.Clone());
            else if (_form == Form.Node) _plain = _node is null ? null : GoCast.Plain(Json.Parse(Json.Write(_node)).RootElement.Clone());
            (_form, _node) = (Form.Plain, null);
            return _plain;
        }
        set => (_form, _plain, _node) = (Form.Plain, value, null);
    }

    /// <summary>The value for the event's default action: what the request sent, or what a handler made of it.</summary>
    public JsonElement Element => _form == Form.Raw ? _raw : Node is { } node ? Json.Parse(Json.Write(node)).RootElement.Clone() : default;
}
