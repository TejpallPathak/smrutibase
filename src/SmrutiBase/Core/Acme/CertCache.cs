namespace SmrutiBase.Acme;

/// <summary>
/// The folder with the account key and the certificates (autocert's DirCache): one file for each, under Go's names
/// ("example.com", "example.com+rsa", "acme_account+key"), readable only by the program's user on Linux and macOS.
/// The names come from the command line's domains, never from a request.
/// </summary>
internal sealed class CertCache(string folder)
{
    /// <summary>The file's text, or null when there is none.</summary>
    public string? Read(string name)
    {
        try { return File.ReadAllText(Path.Combine(folder, name)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    /// <summary>Replaces the file as a whole, so a stopped program never leaves half a key.</summary>
    public void Write(string name, string text)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var temporary = Path.Combine(folder, name + "." + Guid.NewGuid().ToString("N"));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var writer = new StreamWriter(temporary, options)) writer.Write(text);
            File.Move(temporary, Path.Combine(folder, name), overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
