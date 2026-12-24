using System.Text;
using System.Text.RegularExpressions;

namespace SmrutiBase;

/// <summary>One column of an index: an identifier or expression, with its optional COLLATE and ASC/DESC.</summary>
internal sealed record IndexColumn(string Name, string Collate, string Sort);

/// <summary>
/// A CREATE INDEX statement, parsed and rebuilt like PocketBase's tools/dbutils/index.go (ParseIndex, Build,
/// FindSingleColumnUniqueIndex). Collections keep their index list as these statements.
/// </summary>
internal sealed partial class IndexDef
{
    public string SchemaName = "", IndexName = "", TableName = "", Where = "";
    public List<IndexColumn> Columns = [];
    public bool Unique, Optional;

    public bool IsValid => IndexName.Length > 0 && TableName.Length > 0 && Columns.Count > 0;

    private const string TrimChars = "`\"'[]\r\n\t\f\v ";

    public static IndexDef Parse(string sql)
    {
        var result = new IndexDef();
        var m = IndexRegex().Match(sql);
        if (!m.Success) return result;
        result.Unique = m.Groups[1].Value.Trim().Length > 0;
        result.Optional = m.Groups[2].Value.Trim().Length > 0;
        var nameParts = Split(m.Groups[3].Value, '.');
        if (nameParts.Count == 1) result.IndexName = nameParts[0].Trim(TrimChars.ToCharArray());
        else if (nameParts.Count == 2)
        {
            result.SchemaName = nameParts[0].Trim(TrimChars.ToCharArray());
            result.IndexName = nameParts[1].Trim(TrimChars.ToCharArray());
        }
        result.TableName = m.Groups[4].Value.Trim(TrimChars.ToCharArray());
        var raw = Split(m.Groups[5].Value, ',');
        foreach (var col in raw)
        {
            var cm = ColumnRegex().Match(col);
            if (!cm.Success) continue;
            var name = cm.Groups[1].Value.Trim(TrimChars.ToCharArray());
            if (name.Length == 0) continue;
            result.Columns.Add(new IndexColumn(name, cm.Groups[2].Value.Trim(), cm.Groups[3].Value.ToUpperInvariant()));
        }
        if (raw.Count != result.Columns.Count) result.Columns = [];
        result.Where = m.Groups[6].Value.Trim();
        return result;
    }

    /// <summary>The statement in PocketBase's normalised form ("" when the index isn't valid).</summary>
    public string Build()
    {
        if (!IsValid) return "";
        var sb = new StringBuilder("CREATE ");
        if (Unique) sb.Append("UNIQUE ");
        sb.Append("INDEX ");
        if (Optional) sb.Append("IF NOT EXISTS ");
        if (SchemaName.Length > 0) sb.Append('`').Append(SchemaName).Append("`.");
        sb.Append('`').Append(IndexName).Append("` ON `").Append(TableName).Append("` (");
        if (Columns.Count > 1) sb.Append("\n  ");
        var hasCol = false;
        foreach (var col in Columns)
        {
            var name = col.Name.Trim();
            if (name.Length == 0) continue;
            if (hasCol) sb.Append(",\n  ");
            if (col.Name.Contains('(') || col.Name.Contains(' ')) sb.Append(name);
            else sb.Append('`').Append(name).Append('`');
            if (col.Collate.Length > 0) sb.Append(" COLLATE ").Append(col.Collate);
            if (col.Sort.Length > 0) sb.Append(' ').Append(col.Sort.ToUpperInvariant());
            hasCol = true;
        }
        if (hasCol && Columns.Count > 1) sb.Append('\n');
        sb.Append(')');
        if (Where.Length > 0) sb.Append(" WHERE ").Append(Where);
        return sb.ToString();
    }

    /// <summary>dbutils.FindSingleColumnUniqueIndex: the first UNIQUE index on exactly this one column (case-insensitive name).</summary>
    public static IndexDef? FindSingleColumnUnique(IEnumerable<string> indexes, string column)
    {
        foreach (var raw in indexes)
        {
            var idx = Parse(raw);
            if (idx.Unique && idx.Columns.Count == 1 && idx.Columns[0].Name.Equals(column, StringComparison.OrdinalIgnoreCase)) return idx;
        }
        return null;
    }

    /// <summary>PocketBase's tokenizer with one separator: splits outside quotes and parentheses, trimming each part.</summary>
    private static List<string> Split(string s, char separator)
    {
        var parts = new List<string>();
        var depth = 0;
        var quote = '\0';
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (quote != '\0') { if (ch == quote) quote = '\0'; continue; }
            if (ch is '\'' or '"' or '`') quote = ch;
            else if (ch == '(') depth++;
            else if (ch == ')') depth--;
            else if (ch == separator && depth == 0) { parts.Add(s[start..i].Trim()); start = i + 1; }
        }
        var last = s[start..].Trim();
        if (last.Length > 0 || parts.Count > 0) parts.Add(last);
        return parts;
    }

    // Go's \s and \w are ASCII-only, hence the explicit classes.
    [GeneratedRegex(@"(?i)[\t\n\f\r ]*create[\t\n\f\r ]+(unique[\t\n\f\r ]+)?[\t\n\f\r ]*index[\t\n\f\r ]*(if[\t\n\f\r ]+not[\t\n\f\r ]+exists[\t\n\f\r ]+)?([^\t\n\f\r ]*)[\t\n\f\r ]+on[\t\n\f\r ]+([^\t\n\f\r ]*)[\t\n\f\r ]*\(([\s\S]*?)\)(?:[\t\n\f\r ]+where[\t\n\f\r ]+([\s\S]*?))?[\t\n\f\r ]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex IndexRegex();

    [GeneratedRegex(@"(?i)^([\s\S]+?)(?:[\t\n\f\r ]+collate[\t\n\f\r ]+([0-9A-Za-z_]+))?(?:[\t\n\f\r ]+(asc|desc))?[\t\n\f\r ]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ColumnRegex();
}
