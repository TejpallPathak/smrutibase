using System.Collections;
using System.Text;
using SmrutiBase.Jsvm.Template;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// The params of a script's validation error: a Go map, which every error made from one another shares (ozzo-validation's
/// <c>ErrorObject</c> is copied, its map isn't), and in the order Go writes a map in, by name.
/// </summary>
internal sealed class ErrorParams(Dictionary<string, object?> map) : IReadOnlyList<KeyValuePair<string, object>>
{
    public int Count => map.Count;

    public KeyValuePair<string, object> this[int index] => this.ElementAt(index);

    public IEnumerator<KeyValuePair<string, object>> GetEnumerator() =>
        map.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new KeyValuePair<string, object>(p.Key, p.Value!)).ToList().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The error's params as a map, or null when it has none; those of an error that C# made are copied.</summary>
    public static Dictionary<string, object?>? MapOf(FieldError e) => e.Params switch
    {
        null => null,
        ErrorParams own => own.Map,
        var list => list.ToDictionary(p => p.Key, p => (object?)p.Value, StringComparer.Ordinal),
    };

    private Dictionary<string, object?> Map => map;

    /// <summary>The error as a script gave it: its message is a Go template and its text is never put another way.</summary>
    public static FieldError Given(FieldError e) => e.Render is not null ? e : e with { Message = GoErrorText.Raw(e), GoText = null, Render = Render };

    /// <summary>ErrorObject.AddParam: into the map that is there, or into a new one of the copy.</summary>
    public static FieldError Add(FieldError e, string name, object? value)
    {
        var params_ = MapOf(e) ?? new(StringComparer.Ordinal);
        params_[name] = value;
        return Given(e.Params is ErrorParams ? e : e with { Params = new ErrorParams(params_) });
    }

    /// <summary>ErrorObject.Error(): the message as a template of the params. What was written before a mistake stays.</summary>
    public static string Render(FieldError e)
    {
        var text = new StringBuilder();
        try
        {
            TextTemplate.New("err").Parse(e.Message).Execute(GoValue.FromExport(MapOf(e), null), null, text);
        }
        catch (TemplateParseException bad)
        {
            throw new GoPanicException(bad.Message); // template.Must
        }
        catch (TemplateExecException)
        {
        }
        return text.ToString();
    }
}
