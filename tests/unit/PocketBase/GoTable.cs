using System.Text.Json;

namespace SmrutiBase.Tests;

/// <summary>
/// The tables of PocketBase's own Go tests (vectors/pocketbase.json, made by tools/gen-go-tests.mjs; MIT License, Copyright
/// (c) 2022 - present, Gani Georgiev). A test runs every row of a table and lists all that are wrong.
/// </summary>
static class GoTable
{
    private static readonly Lazy<JsonDocument> Tables = new(() => Vectors.Read("pocketbase.json"));

    /// <summary>
    /// Runs <paramref name="check"/> on each row of a Go test's table; it returns what is wrong, or null. Rows with Go code
    /// in a cell can't be run: their number is written in the test, so none is left out unseen.
    /// </summary>
    public static void Run(string test, Func<JsonElement, string?> check, int goCode = 0)
    {
        var wrong = new List<string>();
        int left = 0, run = 0;
        foreach (var row in Tables.Value.RootElement.GetProperty(test).EnumerateArray())
        {
            if (row.GetRawText().Contains("\"$go\"", StringComparison.Ordinal)) { left++; continue; }
            run++;
            string? problem;
            try { problem = check(row); }
            catch (Exception ex) { problem = ex.ToString(); }
            if (problem is not null) wrong.Add($"{row.GetRawText()}\n   {problem}");
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {run} cases of {test} are wrong:\n{string.Join('\n', wrong)}");
        Assert.True(run > 0, test + " has no cases");
        Assert.Equal(goCode, left);
    }

    public static string? Equal(object? want, object? got) => Equals(want, got) ? null : $"want {want ?? "null"}\n   got  {got ?? "null"}";

    /// <summary>Checks that a call fails when the table expects an error, and gives <paramref name="want"/> when it doesn't.</summary>
    public static string? Fails(bool expected, Func<object?> call, object? want)
    {
        object? got;
        try { got = call(); }
        catch (Exception ex) when (ex is not (NullReferenceException or InvalidCastException or IndexOutOfRangeException or KeyNotFoundException))
        {
            return expected ? null : "unexpected error: " + ex.Message;
        }
        return expected ? $"an error is expected, got {got ?? "null"}" : Equal(want, got);
    }

    public static string Text(this JsonElement row, string cell) => row.GetProperty(cell) is { ValueKind: not JsonValueKind.Null } v ? v.GetString()! : "";
    /// <summary>A number of a struct's field; Go leaves out what is 0.</summary>
    public static int Number(this JsonElement value, string field) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(field, out var v) ? v.GetInt32() : 0;

    public static bool Flag(this JsonElement row, string cell) => row.GetProperty(cell).GetBoolean();

    /// <summary>A list of texts; Go's nil is an empty one.</summary>
    public static List<string> Texts(this JsonElement row, string cell) =>
        row.GetProperty(cell) is { ValueKind: JsonValueKind.Array } v ? [.. v.EnumerateArray().Select(x => x.GetString()!)] : [];

    /// <summary>A cell of type any, as the value a program would pass.</summary>
    public static object? Value(this JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => e.GetRawText().AsSpan().ContainsAny('.', 'e', 'E') ? e.GetDouble() : (object)e.GetInt64(),
        JsonValueKind.Array => e.EnumerateArray().Select(Value).ToList(),
        JsonValueKind.Object when e.TryGetProperty("$type", out var type) => type.GetString() switch
        {
            "int32" => e.GetProperty("value").GetInt32(),
            "uint" or "uint32" => e.GetProperty("value").GetUInt32(),
            "uint64" => e.GetProperty("value").GetUInt64(),
            "int64" => e.GetProperty("value").GetInt64(),
            var other => throw new NotSupportedException("a Go " + other),
        },
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => Value(p.Value)),
        _ => null,
    };
}
