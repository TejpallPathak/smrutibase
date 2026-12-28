using System.Text.Json;

namespace SmrutiBase.Tests.JsonText;

/// <summary>A json field's text in an answer: compact, with only the escapes that are needed, as Go's json v2 writes it.</summary>
public class StoredJsonTests
{
    static string Written(string json) => Json.Write(w => Json.WriteStored(w, json));

    [Theory]
    [InlineData("{\"a\":1,\"b\":[true,null,\"c d\"]}")]
    [InlineData("\"\\b\\f\\n\\r\\t\\\"\\\\\"")]
    [InlineData("\"\\u0001\\u001f\"")]
    [InlineData("{\"a\":1.0,\"b\":1E5,\"c\":-0,\"d\":12345678901234567890}")]
    [InlineData("\"ends with \\\\\"")]
    public void A_compact_text_stays_as_it_is(string json)
    {
        Assert.True(Json.IsCompact(json));
        Assert.Equal(json, Written(json));
    }

    [Theory]
    [InlineData("{ \"a\" :\r\n\t[ 1 , 2 ] }", "{\"a\":[1,2]}")]
    [InlineData("\"\\u0041\\/\\u00e9\\ud83d\\ude00\"", "\"A/é😀\"")]
    [InlineData("\"\\u001F\\u000a\\u007f\"", "\"\\u001f\\n\u007f\"")]
    [InlineData("{\"\\u0061 b\":1.50}", "{\"a b\":1.50}")]
    [InlineData("\"x\\ud83dy\"", "\"x\ufffdy\"")]
    [InlineData("\"\\ude00\\ud83d\"", "\"\ufffd\ufffd\"")]
    public void Any_other_text_is_written_again(string json, string expected)
    {
        Assert.False(Json.IsCompact(json));
        Assert.Equal(expected, Written(json));
    }

    [Theory]
    [InlineData("{ broken", "{ broken")]
    [InlineData("\"open", "\"open")]
    public void What_is_no_JSON_stays_as_another_program_stored_it(string json, string expected) => Assert.Equal(expected, Written(json));

    [Theory]
    [InlineData("{\"a\":1,\"b\":{\"a\":1}}", true)]
    [InlineData("{\"a\":1,\"a\":2}", false)]
    [InlineData("{\"a\":1,\"\\u0061\":2}", false)]
    [InlineData("{\"x\":[{\"a\":1,\"a\":2}]}", false)]
    [InlineData("\"x\\ud83dy\"", true)]
    [InlineData("{\"\\ud83d\":1,\"b\":2}", true)]
    [InlineData("[1,]", false)]
    public void A_name_comes_once_in_an_object(string json, bool valid) => Assert.Equal(valid, Json.IsValid(json));
}
