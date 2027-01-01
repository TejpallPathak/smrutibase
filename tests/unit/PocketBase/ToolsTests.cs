using System.Text;
using System.Text.Json;
using SmrutiBase.Mail;

namespace SmrutiBase.Tests;

/// <summary>PocketBase's tests of its small tools packages (dbutils, inflector, list, mailer, security, tokenizer, types, cron) on the ports.</summary>
public class ToolsTests
{
    // ---- tools/dbutils ----

    private static IndexDef Index(JsonElement e)
    {
        string Get(JsonElement x, string name) => x.TryGetProperty(name, out var v) ? v.GetString()! : "";
        bool Is(string name) => e.TryGetProperty(name, out var v) && v.GetBoolean();
        if (e.ValueKind == JsonValueKind.Array) return new IndexDef(); // dbutils.Index{}
        return new IndexDef
        {
            Unique = Is("Unique"), Optional = Is("Optional"), SchemaName = Get(e, "SchemaName"), IndexName = Get(e, "IndexName"),
            TableName = Get(e, "TableName"), Where = Get(e, "Where"),
            Columns = e.TryGetProperty("Columns", out var cols) && cols.ValueKind == JsonValueKind.Array
                ? [.. cols.EnumerateArray().Select(c => new IndexColumn(Get(c, "Name"), Get(c, "Collate"), Get(c, "Sort")))] : [],
        };
    }

    private static string Show(IndexDef i) =>
        $"{i.Unique} {i.Optional} [{i.SchemaName}] [{i.IndexName}] [{i.TableName}] ({string.Join(" | ", i.Columns)}) where [{i.Where}]";

    [Fact]
    public void ParseIndex() =>
        GoTable.Run("tools/dbutils/index_test.go:TestParseIndex", row => GoTable.Equal(Show(Index(row.GetProperty("expected"))), Show(IndexDef.Parse(row.Text("index")))));

    [Fact]
    public void IndexIsValid() =>
        GoTable.Run("tools/dbutils/index_test.go:TestIndexIsValid", row => GoTable.Equal(row.Flag("expected"), Index(row.GetProperty("index")).IsValid));

    [Fact]
    public void IndexBuild() =>
        GoTable.Run("tools/dbutils/index_test.go:TestIndexBuild", row => GoTable.Equal(row.Text("expected"), Index(row.GetProperty("index")).Build()));

    [Fact]
    public void FindSingleColumnUniqueIndex() =>
        GoTable.Run("tools/dbutils/index_test.go:TestFindSingleColumnUniqueIndex", row =>
            GoTable.Equal(row.Flag("expected"), IndexDef.FindSingleColumnUnique(row.Texts("indexes"), row.Text("column")) is not null));

    [Fact]
    public void JsonExtract() =>
        GoTable.Run("tools/dbutils/json_test.go:TestJSONExtract", row => GoTable.Equal(row.Text("expected"), Sql.JsonExtract($"[[{row.Text("column")}]]", row.Text("path"))));

    // ---- tools/inflector, tools/list ----

    [Fact]
    public void UcFirst() => GoTable.Run("tools/inflector/inflector_test.go:TestUcFirst", row => GoTable.Equal(row.Text("expected"), Inflector.UcFirst(row.Text("val"))));

    [Fact]
    public void Columnify() => GoTable.Run("tools/inflector/inflector_test.go:TestColumnify", row => GoTable.Equal(row.Text("expected"), Go.Columnify(row.Text("val"))));

    [Fact]
    public void Sentenize() => GoTable.Run("tools/inflector/inflector_test.go:TestSentenize", row => GoTable.Equal(row.Text("expected"), Inflector.Sentenize(row.Text("val"))));

    [Fact]
    public void Snakecase() => GoTable.Run("tools/inflector/inflector_test.go:TestSnakecase", row => GoTable.Equal(row.Text("expected"), Inflector.Snakecase(row.Text("val"))));

    [Fact]
    public void Camelize() => GoTable.Run("tools/inflector/inflector_test.go:TestCamelize", row => GoTable.Equal(row.Text("expected"), Inflector.Camelize(row.Text("val"))));

    [Fact]
    public void Slugify() => GoTable.Run("tools/inflector/inflector_test.go:TestSlugify", row => GoTable.Equal(row.Text("expected"), Inflector.Slugify(row.Text("value"), row.Text("delimiter"))));

    [Fact]
    public void Singularize() => GoTable.Run("tools/inflector/singularize_test.go:TestSingularize", row => GoTable.Equal(row.Text("expected"), Inflector.Singularize(row.Text("word"))));

    [Fact]
    public void ExistInSliceWithRegex() =>
        GoTable.Run("tools/list/list_test.go:TestExistInSliceWithRegex", row => GoTable.Equal(row.Flag("expected"), FilterBuilder.ExistInSliceWithRegex(row.Text("item"), row.Texts("list"))));

    [Fact]
    public void ToUniqueStringSlice() =>
        GoTable.Run("tools/list/list_test.go:TestToUniqueStringSlice", row =>
            GoTable.Equal(string.Join("|", row.Texts("expected")), string.Join("|", GoCast.ToUniqueStringSlice(row.GetProperty("value").Value()))), goCode: 1);

    // ---- tools/mailer ----

    [Fact]
    public void Html2Text() => GoTable.Run("tools/mailer/html2text_test.go:TestHTML2Text", row => GoTable.Equal(row.Text("expected"), HtmlToText.Convert(row.Text("html"))));

    // ---- tools/security ----

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public void Hashes()
    {
        GoTable.Run("tools/security/crypto_test.go:TestMD5", row => GoTable.Equal(row.Text("expected"), Crypto.Md5Hex(Utf8(row.Text("code")))));
        GoTable.Run("tools/security/crypto_test.go:TestSHA256", row => GoTable.Equal(row.Text("expected"), Crypto.Sha256Hex(Utf8(row.Text("code")))));
        GoTable.Run("tools/security/crypto_test.go:TestSHA512", row => GoTable.Equal(row.Text("expected"), Convert.ToHexStringLower(Sha512.Hash512(Utf8(row.Text("code"))))));
        GoTable.Run("tools/security/crypto_test.go:TestHS256", row =>
        {
            var hash = new byte[32];
            Crypto.HmacSha256(Utf8(row.Text("secret")), Utf8(row.Text("text")), hash);
            return GoTable.Equal(row.Text("expected"), Convert.ToHexStringLower(hash));
        });
        GoTable.Run("tools/security/crypto_test.go:TestHS512", row =>
            GoTable.Equal(row.Text("expected"), Convert.ToHexStringLower(Crypto.HmacSha512(Utf8(row.Text("secret")), Utf8(row.Text("text"))))));
        GoTable.Run("tools/security/crypto_test.go:TestS256Challenge", row =>
        {
            var s = new Sha256();
            s.Append(Utf8(row.Text("code")));
            var hash = new byte[32];
            s.Finish(hash);
            return GoTable.Equal(row.Text("expected"), GoBase64.RawUrl.Encode(hash));
        });
    }

    [Fact]
    public void Encrypt_and_Decrypt()
    {
        GoTable.Run("tools/security/encrypt_test.go:TestEncrypt", row => GoTable.Fails(row.Flag("expectError"),
            () => Encoding.UTF8.GetString(SettingsCipher.Decrypt(SettingsCipher.Encrypt(Utf8(row.Text("data")), row.Text("key")), row.Text("key"))), row.Text("data")));
        GoTable.Run("tools/security/encrypt_test.go:TestDecrypt", row => GoTable.Fails(row.Flag("expectError"),
            () => Encoding.UTF8.GetString(SettingsCipher.Decrypt(row.Text("cipher"), row.Text("key"))), row.Text("expectedData")));
    }

    private static string Claims(IEnumerable<KeyValuePair<string, object?>>? claims) =>
        string.Join(", ", (claims ?? []).OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"));

    [Fact]
    public void ParseJwt() =>
        GoTable.Run("tools/security/jwt_test.go:TestParseJWT", row => GoTable.Fails(row.Flag("expectError"),
            () => Claims(GoJwt.ParseHs256(row.Text("token"), row.Text("secret"))), Claims(row.GetProperty("expectClaims").Value() as Dictionary<string, object?>)));

    [Theory]
    [InlineData("", 0, false)]
    [InlineData("", 10, true)]
    [InlineData("test", 10, true)]
    public void NewJwt(string key, long seconds, bool valid)
    {
        Dictionary<string, object?> payload = key.Length == 0 ? [] : new() { ["name"] = "test" };
        var token = GoJwt.NewHs256(payload, key, seconds);
        if (!valid)
        {
            Assert.Equal("token has invalid claims: token is expired", Assert.Throws<GoJwtException>(() => GoJwt.ParseHs256(token, key)).Message);
            return;
        }
        var claims = GoJwt.ParseHs256(token, key);
        Assert.True(claims.Remove("exp"));
        Assert.Equal(payload, claims);
        Assert.Throws<GoJwtException>(() => GoJwt.ParseHs256(token, key + "x"));
    }

    // ---- tools/tokenizer ----

    [Theory]
    [InlineData("", ",", "")]
    [InlineData("a, b, c, d, e 123, \"abc\"", "", "a, b, c, d, e 123, \"abc\"")]
    [InlineData("a, b , c  , d e  , \"a,b,  c  \" , ,, ,\t  (123, 456)\n\t\t\t", ",", "a|b|c|d e|\"a,b,  c  \"|(123, 456)")]
    [InlineData("a & b c  d &(e + f) &  \"g & h\" & & &", "&", "a|b c  d|(e + f)|\"g & h\"")]
    [InlineData("a, b, (c,d)", ",", "a|b|(c|d)", true)]
    public void Tokenizer_ScanAll(string content, string separators, string want, bool ignoreParenthesis = false) =>
        Assert.Equal(want, string.Join("|", new Tokenizer(content, separators.ToCharArray(), m => new FormatException(m), ignoreParenthesis: ignoreParenthesis).ScanAll()));

    [Theory]
    [InlineData("(a,b() c", "unbalanced parenthesis or quoted expression: \"(a,b() c\"")]
    [InlineData("'asd\"", "unbalanced parenthesis or quoted expression: \"'asd\\\"\"")]
    public void Tokenizer_refuses_what_is_left_open(string content, string error) =>
        Assert.Equal(error, Assert.Throws<FormatException>(() => new Tokenizer(content, [','], m => new FormatException(m)).ScanAll()).Message);

    // ---- tools/types ----

    [Fact]
    public void ParseDateTime() =>
        GoTable.Run("tools/types/datetime_test.go:TestParseDateTime", row => GoTable.Equal(row.Text("expected"), GoDate.Format(GoDate.ParseDateTime(row.GetProperty("value").Value()))), goCode: 2);

    [Fact]
    public void DateTimeScan() =>
        GoTable.Run("tools/types/datetime_test.go:TestDateTimeScan", row => GoTable.Equal(row.Text("expected"), GoDate.Format(GoDate.ParseDateTime(row.GetProperty("value").Value()))), goCode: 2);

    [Fact]
    public void DateTimeMarshalJson() =>
        GoTable.Run("tools/types/datetime_test.go:TestDateTimeMarshalJSON", row => GoTable.Equal(row.Text("expected"), "\"" + GoDate.Format(GoDate.ParseDateTime(row.Text("date"))) + "\""));

    [Fact]
    public void GeoPointString() =>
        GoTable.Run("tools/types/geo_point_test.go:TestGeoPointStringAndValue", row =>
        {
            var p = row.GetProperty("point");
            var point = p.ValueKind == JsonValueKind.Array ? default : new GeoPoint(p.GetProperty("Lon").GetDouble(), p.GetProperty("Lat").GetDouble());
            return GoTable.Equal(row.Text("expected"), point.ToString());
        });
}
