using System.IO.Compression;
using System.Text;

namespace SmrutiBase.Jsvm;

public sealed partial class JsvmPlugin
{
    const string TypesFileName = "types.d.ts";

    // The first line's "// " and 10 characters, by which an old file is known.
    const int StampLength = 13;

    /// <summary>
    /// PocketBase's refreshTypesFile: writes the JavaScript API's TypeScript declarations into the types folder (the data
    /// folder by default) for editors, unless the file there is this version's already.
    /// </summary>
    void RefreshTypesFile()
    {
        var path = GoFilepath.Join(_config.TypesDir, TypesFileName);
        GoOs.MkdirAll(GoFilepath.Dir(path), 0x1FF);
        using var types = new BrotliStream(typeof(JsvmPlugin).Assembly.GetManifestResourceStream("types.d.ts.br")!, CompressionMode.Decompress);
        var stamp = new byte[StampLength];
        types.ReadExactly(stamp);
        if (File.Exists(path))
        {
            var old = new byte[StampLength];
            using var existing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (existing.ReadAtLeast(old, StampLength, throwOnEndOfStream: false) == StampLength && old.AsSpan().SequenceEqual(stamp)) return;
        }
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        file.Write(stamp);
        types.CopyTo(file);
    }

    /// <summary>
    /// An empty hooks file gets a reference to the declarations, so an editor knows <c>$app</c> and the rest as soon as
    /// the file is made. A file with any content is left alone.
    /// </summary>
    void PrependTypesReference(string name)
    {
        var path = GoFilepath.Join(_config.HooksDir, name);
        var types = GoFilepath.Join(_config.TypesDir, TypesFileName);
        string relative;
        try
        {
            relative = GoFilepath.Rel(_config.HooksDir, types);
        }
        catch (Exception)
        {
            relative = types; // no relative path between the two (another drive)
        }
        if (new FileInfo(path) is { Exists: true, Length: 0 }) File.WriteAllBytes(path, Encoding.UTF8.GetBytes("/// <reference path=\"" + relative + "\" />\n\n"));
    }
}
