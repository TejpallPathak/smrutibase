using System.Text.RegularExpressions;

namespace SmrutiBase.Tests.Repository;

/// <summary>What the documents and the agents' skills say about this repository stays true: the scripts and files they
/// name exist, their links work, and the results they tell a reader to expect are the same everywhere. The skill for
/// people who use SmrutiBase (skills/smrutibase) has a test of its own that runs its examples: tests/skill.</summary>
public class DocumentTests
{
    static string Read(string file) => File.ReadAllText(Path.Combine(VersionTests.Root, file));

    public static TheoryData<string> Documents()
    {
        var files = new List<string> { "README.md", "AGENTS.md", "CLAUDE.md", "CONTRIBUTING.md", "SECURITY.md", "src/SmrutiBase/PACKAGE.md" };
        foreach (var (folder, depth) in new[] { ("docs", SearchOption.TopDirectoryOnly), (".claude/skills", SearchOption.AllDirectories), ("skills", SearchOption.AllDirectories) })
            files.AddRange(Directory.EnumerateFiles(Path.Combine(VersionTests.Root, folder), "*.md", depth)
                .Select(f => Path.GetRelativePath(VersionTests.Root, f).Replace('\\', '/')));
        return new TheoryData<string>(files.Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Documents))]
    public void Scripts_and_tests_it_names_exist(string document)
    {
        var missing = Regex.Matches(Read(document), @"(?<![\w./-])(?:tests|tools|samples)/[\w./-]+\.(?:mjs|sh|cmd|csproj)\b").Select(m => m.Value)
            .Where(f => !f.Contains("/node_modules/")) // installed by npm, not part of the repository
            .Distinct().Where(f => !File.Exists(Path.Combine(VersionTests.Root, f)));
        Assert.Empty(missing);
    }

    [Theory]
    [MemberData(nameof(Documents))]
    public void Its_links_work(string document)
    {
        var folder = Path.GetDirectoryName(Path.Combine(VersionTests.Root, document))!;
        var broken = Regex.Matches(Read(document), @"\]\((?![a-z]+:|#)([^)#\s]+)").Select(m => m.Groups[1].Value)
            .Distinct().Where(link => !Path.Exists(Path.Combine(folder, link)));
        Assert.Empty(broken);
    }

    /// <summary>CLAUDE.md, section 4, says after each test what to expect. The test skill says the same.</summary>
    [Fact]
    public void The_test_skill_expects_what_CLAUDE_md_expects()
    {
        var expected = Regex.Matches(Read("CLAUDE.md"), "# expect ((?:\"[^\"]+\"[^\"\\n]*)+)")
            .SelectMany(line => Regex.Matches(line.Groups[1].Value, "\"([^\"]+)\"")).Select(m => m.Groups[1].Value).ToList();
        Assert.True(expected.Count >= 8, $"only {expected.Count} expected results found in CLAUDE.md");
        var skill = Read(".claude/skills/smrutibase-test/SKILL.md").Replace("<rid>", "win-x64");
        var others = expected.FindAll(text => !skill.Contains(text));
        Assert.Empty(others);
    }

    [Fact]
    public void The_number_of_probes_is_the_number_of_files()
    {
        var probes = Directory.EnumerateFiles(Path.Combine(VersionTests.Root, "tests", "probe"), "*-probe.mjs").Count();
        foreach (var file in new[] { "CLAUDE.md", ".claude/skills/smrutibase-test/SKILL.md", "docs/TESTING.md" })
            Assert.Contains($"Probes: all {probes} passed", Read(file));
    }
}
