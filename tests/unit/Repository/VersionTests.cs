using System.Reflection;
using System.Text.RegularExpressions;

namespace SmrutiBase.Tests.Repository;

/// <summary>There is one version number, in src/Directory.Build.props. The library is built with it, and everything that
/// names the version for a reader or a build says the same.</summary>
public class VersionTests
{
    internal static readonly string Root = FindRoot();

    static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "SmrutiBase.slnx"))) return dir.FullName;
        throw new InvalidOperationException("SmrutiBase.slnx isn't in a folder above the tests");
    }

    static string Find(string file, string pattern)
    {
        var match = Regex.Match(File.ReadAllText(Path.Combine(Root, file)), pattern);
        Assert.True(match.Success, $"{file} has no text like {pattern}");
        return match.Groups[1].Value;
    }

    static string Version => Find("src/Directory.Build.props", "<Version>([^<]+)</Version>");

    [Fact]
    public void The_library_is_built_with_the_version()
    {
        var built = typeof(SmrutiApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.Equal(Version, built.Split('+')[0]); // a build in a git checkout adds "+<commit>"
    }

    [Theory]
    [InlineData("samples/custom-server/CustomServer.csproj", "Include=\"SmrutiBase\" Version=\"([^\"]+)\"")]
    [InlineData("docs/EXTENDING.md", "Include=\"SmrutiBase\" Version=\"([^\"]+)\"")]
    [InlineData("docs/EXTENDING.md", @"SmrutiBase\.([0-9]+\.[0-9]+\.[0-9]+)\.nupkg")]
    [InlineData("README.md", @"\bIt is version ([0-9]+\.[0-9]+\.[0-9]+)")]
    [InlineData("skills/smrutibase/SKILL.md", @"Written for SmrutiBase ([0-9]+\.[0-9]+\.[0-9]+)")]
    [InlineData("CLAUDE.md", @"\*\*Where it stands:\*\* version ([0-9]+\.[0-9]+\.[0-9]+)")]
    public void Every_mention_names_the_version(string file, string pattern) => Assert.Equal(Version, Find(file, pattern));

    [Fact]
    public void No_project_has_a_version_of_its_own()
    {
        var own = Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(f => Regex.IsMatch(File.ReadAllText(f), "<(Version|VersionPrefix|AssemblyVersion|FileVersion|InformationalVersion)>"))
            .Select(f => Path.GetFileName(f));
        Assert.Empty(own);
    }
}
