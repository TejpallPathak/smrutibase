using System.Text;
using System.Text.RegularExpressions;
using SmrutiBase.Mail;

namespace SmrutiBase.Tests;

/// <summary>
/// The HTML parser that makes an email's plain-text part (Core/Mail/HtmlParser.cs) on the tests of the Go package it is a
/// port of, golang.org/x/net/html: vectors/html.json has the html5lib suite's documents and the Go project's own, with
/// the tree each must give. PocketBase never parses a fragment or without scripting, so those cases are left out.
/// </summary>
public partial class HtmlParserTests
{
    [Fact]
    public void Gives_the_tree_of_every_document_of_the_Go_package()
    {
        using var file = Vectors.Read("html.json");
        var (run, wrong) = (0, new List<string>());
        foreach (var c in file.RootElement.GetProperty("cases").EnumerateArray())
        {
            if (c.TryGetProperty("context", out _) || c.TryGetProperty("scripting", out _)) continue;
            run++;
            var (name, html, want) = (c.GetProperty("name").GetString()!, c.GetProperty("data").GetString()!, Attributes(c.GetProperty("tree").GetString()!));
            string got;
            try
            {
                var tree = new StringBuilder();
                var document = HtmlParser.Parse(Encoding.UTF8.GetBytes(html));
                for (var n = document.FirstChild; n is not null; n = n.NextSibling) Dump(tree, n, 0);
                got = Attributes(tree.ToString().TrimEnd('\n'));
            }
            catch (Exception e)
            {
                got = e.GetType().Name + ": " + e.Message;
            }
            if (got != want) wrong.Add($"{name}: {html}\n-- want\n{want}\n-- got\n{got}\n");
        }
        Assert.True(run > 1500, $"{run} documents");
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {run} trees differ:\n" + string.Join("\n", wrong));
    }

    // The port leaves the names of SVG and MathML attributes in lower case (viewbox): nothing it is used for reads them. An
    // element's attributes are listed by name, so their order changes with it.
    private static string Attributes(string tree)
    {
        var lines = AttributeName().Replace(tree, m => m.Value.ToLowerInvariant()).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var from = i;
            while (i < lines.Length && AttributeName().IsMatch(lines[i])) i++;
            Array.Sort(lines, from, i - from, StringComparer.Ordinal);
        }
        return string.Join('\n', lines);
    }

    [GeneratedRegex("""^\| +[^"<\s]+(?: [^"<\s]+)?=""", RegexOptions.Multiline)]
    private static partial Regex AttributeName();

    // parse_test.go's dumpLevel
    private static void Dump(StringBuilder to, HtmlNode n, int level)
    {
        void Line(string text) => to.Append("| ").Append(' ', 2 * level).Append(text).Append('\n');
        switch (n.Type)
        {
            case HtmlNodeType.Element:
                Line(n.Namespace.Length > 0 ? $"<{n.Namespace} {n.Data}>" : $"<{n.Data}>");
                level++;
                foreach (var a in n.Attr.OrderBy(a => a.Key, StringComparer.Ordinal))
                    Line((a.Namespace.Length > 0 ? a.Namespace + " " : "") + $"{a.Key}=\"{a.Val}\"");
                if (n is { Namespace: "", Data: "template" })
                {
                    Line("content");
                    level++;
                }
                break;
            case HtmlNodeType.Text:
                Line($"\"{n.Data}\"");
                break;
            case HtmlNodeType.Comment:
                Line($"<!-- {n.Data} -->");
                break;
            case HtmlNodeType.Doctype:
                string Of(string key) => n.Attr.Where(a => a.Key == key).Select(a => a.Val).FirstOrDefault() ?? "";
                var (p, s) = (Of("public"), Of("system"));
                Line($"<!DOCTYPE {n.Data}{(p.Length > 0 || s.Length > 0 ? $" \"{p}\" \"{s}\"" : "")}>");
                break;
            default:
                throw new InvalidOperationException($"unexpected {n.Type} node");
        }
        for (var c = n.FirstChild; c is not null; c = c.NextSibling) Dump(to, c, level);
    }
}
