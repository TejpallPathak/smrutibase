// Shared by the engine checks: the JS files, medians and one JSON line per result.
using System.Text;
using System.Text.Json;

static class Shared
{
    public static string Js(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, name));

    public static double Median(List<double> xs) { xs.Sort(); return xs[xs.Count / 2]; }

    /// <summary>Prints one JSON object: string values as strings, numbers as numbers.</summary>
    public static void Line(params (string Key, object Value)[] fields)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            foreach (var (k, v) in fields)
            {
                switch (v)
                {
                    case string s: w.WriteString(k, s); break;
                    case double d: w.WriteNumber(k, Math.Round(d, 3)); break;
                    case long l: w.WriteNumber(k, l); break;
                    case int i: w.WriteNumber(k, i); break;
                    default: w.WriteString(k, v.ToString()); break;
                }
            }
            w.WriteEndObject();
        }
        Console.WriteLine(Encoding.UTF8.GetString(ms.ToArray()));
    }

    /// <summary>The loop mode's script: n iterations of one expression inside a function.</summary>
    public static string Loop(int n, string expr) =>
        "(() => { let r; for (let i = 0; i < " + n + "; i++) { r = " + expr + "; } return String(r); })()";
}
