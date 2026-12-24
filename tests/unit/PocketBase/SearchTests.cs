using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace SmrutiBase.Tests;

/// <summary>PocketBase's tests of its tools/search package on Core/Filter.cs: filters, sorting, functions.</summary>
public class SearchTests
{
    // PocketBase quotes names as [[name]], the port as `name`.
    private static string Quoted(string sql) => sql.Replace('`', '\u0001').Replace("[[", "`").Replace("]]", "`");

    [Fact]
    public void FilterDataBuildExpr()
    {
        GoTable.Run("tools/search/filter_test.go:TestFilterDataBuildExpr", row =>
        {
            var resolver = new SimpleFieldResolver(new SqlParams(), "test1", "test2", "test3", @"^test4_\w+$", @"^test5\.[\w\.\:]*\w+$");
            string sql;
            try { sql = FilterBuilder.BuildExpr(row.Text("filterData"), resolver); }
            catch (FilterException ex) { return row.Flag("expectError") ? null : "unexpected error: " + ex.Message; }
            if (row.Flag("expectError")) return "an error is expected, got " + sql;
            // {:TEST} stands for a parameter
            var pattern = "^" + Regex.Escape(Quoted(row.Text("expectPattern"))).Replace(@"\{:TEST}", @"\$p\d+") + @"\z";
            return Regex.IsMatch(sql, pattern) ? null : "got " + sql;
        });
    }

    [Fact]
    public void FilterDataBuildExprWithLimit() =>
        GoTable.Run("tools/search/filter_test.go:TestFilterDataBuildExprWithLimit", row =>
        {
            var resolver = new SimpleFieldResolver(new SqlParams(), @"^\w+$");
            return GoTable.Fails(row.Flag("expectError"), () => { FilterBuilder.BuildExpr(row.Text("filter"), resolver, row.GetProperty("limit").GetInt32()); return null; }, null);
        });

    [Fact]
    public void SortFieldBuildExpr() =>
        GoTable.Run("tools/search/sort_test.go:TestSortFieldBuildExpr", row =>
        {
            var resolver = new SimpleFieldResolver(new SqlParams(), "test1", "test2", "test3");
            var field = row.GetProperty("sortField");
            var direction = field[1].GetProperty("$name").GetString() == "search.SortDesc" ? "DESC" : "ASC";
            return GoTable.Fails(row.Flag("expectError"), () => FilterBuilder.SortExpr(field[0].GetString()!, direction, resolver), Quoted(row.Text("expectExpression")));
        });

    [Fact]
    public void ParseSortFromString() =>
        GoTable.Run("tools/search/sort_test.go:TestParseSortFromString", row =>
            GoTable.Equal(row.Text("expected"), "[" + string.Join(",", FilterBuilder.ParseSort(row.Text("value")).Select(f =>
                $"{{\"name\":{JsonSerializer.Serialize(f.Name)},\"direction\":\"{f.Direction}\"}}")) + "]"));

    [Fact]
    public void SimpleFieldResolverResolve() =>
        GoTable.Run("tools/search/simple_field_resolver_test.go:TestSimpleFieldResolverResolve", row =>
        {
            var resolver = new SimpleFieldResolver(new SqlParams(), "test", @"^test_regex\d+$", "Test columnify!", "data.test");
            return GoTable.Fails(row.Flag("expectError"), () => resolver.Resolve(row.Text("fieldName")).Identifier, Quoted(row.Text("expectName")));
        });

    private static Token Token(JsonElement e) => new(e.GetProperty("Type").GetProperty("$name").GetString() switch
    {
        "fexpr.TokenNumber" => TokenType.Number,
        "fexpr.TokenText" => TokenType.Text,
        "fexpr.TokenIdentifier" => TokenType.Identifier,
        "fexpr.TokenFunction" => TokenType.Function,
        var other => throw new NotSupportedException(other),
    }, e.GetProperty("Literal").GetString()!);

    // Every value is given as a parameter, then SQLite computes the expression.
    private static object? Compute(string function, params Token[] args)
    {
        var p = new SqlParams();
        var result = FilterBuilder.ResolveToken(new Token(TokenType.Function, function, args), new SimpleFieldResolver(p));
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT " + result.Identifier;
        p.Apply(cmd);
        return cmd.ExecuteScalar();
    }

    [Fact]
    public void TokenFunctionsGeoDistanceExec() =>
        GoTable.Run("tools/search/token_functions_test.go:TestTokenFunctionsGeoDistanceExec", row =>
        {
            var km = Compute("geoDistance", [.. row.Texts("coords").Select(c => new Token(TokenType.Number, c))]);
            return GoTable.Equal(row.Text("expected"), ((double)km!).ToString("F2", CultureInfo.InvariantCulture));
        });

    [Fact]
    public void TokenFunctionsStrftimeExec() =>
        Assert.Equal("2027-06", Compute("strftime", new(TokenType.Text, "%Y-%m"), new(TokenType.Text, "2026-01-02 01:02:03.456Z"), new(TokenType.Text, "+1 years"), new(TokenType.Text, "+5 months")));

    [Theory]
    [InlineData("geoDistance(1, 2, 3)", "[geoDistance] expected 4 arguments, got 3")]
    [InlineData("geoDistance(1, 2, 3, 4, 5)", "[geoDistance] expected 4 arguments, got 5")]
    [InlineData("geoDistance(1, 2, 3, 'a')", "[geoDistance] argument 3 must be an identifier or number")]
    [InlineData("strftime()", "[strftime] expected at least 1 arguments, got 0")]
    [InlineData("strftime('1','2','3','4','5','6','7','8','9','10','11')", "[strftime] too many arguments (max allowed 10, got 11)")]
    [InlineData("strftime(1)", "[strftime] expects the first argument to be a format string")]
    [InlineData("strftime('a', 'b', 1)", "[strftime] invalid modifier argument 0 - can be only string")]
    public void Functions_check_their_arguments(string call, string error)
    {
        var ex = Assert.Throws<FilterException>(() => FilterBuilder.BuildExpr(call + " = 1", new SimpleFieldResolver(new SqlParams())));
        Assert.Contains(error, ex.Message);
    }
}
