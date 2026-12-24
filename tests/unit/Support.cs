using System.Text.Json;

namespace SmrutiBase.Tests;

/// <summary>Test data in tests/unit/vectors, copied beside the test program.</summary>
static class Vectors
{
    public static JsonDocument Read(string name) => JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "vectors", name)));
}

/// <summary>A folder of its own for a test, deleted with everything in it.</summary>
sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("sb-unit-").FullName;
    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(Path, recursive: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 20)
            {
                Thread.Sleep(50); // Windows: a virus scanner or the indexer has a file open for a moment
            }
        }
    }
}

/// <summary>The tests that measure time or change something of the whole process: they run one after another, with nothing beside them.</summary>
[CollectionDefinition(Alone, DisableParallelization = true)]
public class Timing
{
    public const string Alone = "timing";
}
