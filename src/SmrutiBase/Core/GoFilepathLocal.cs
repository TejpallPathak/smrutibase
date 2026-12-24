using System.Runtime.InteropServices;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

// internal/filepathlite's IsLocal and Localize, and io/fs's ValidPath (Go 1.27.5), which os.Root and os.DirFS check
// names with.
internal static partial class GoFilepath
{
    /// <summary>filepathlite's errInvalidPath.</summary>
    public static GoNetError ErrInvalidPath() => new("invalid path");

    /// <summary>
    /// io/fs's <c>ValidPath</c>: a slash-separated path without empty, "." or ".." elements and without a leading or
    /// trailing slash ("." alone is valid). Invalid UTF-8 (a lone surrogate here) is refused.
    /// </summary>
    public static bool ValidPath(string name)
    {
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsHighSurrogate(name[i]) && i + 1 < name.Length && char.IsLowSurrogate(name[i + 1])) i++;
            else if (char.IsSurrogate(name[i])) return false;
        }
        if (name == ".") return true;
        while (true)
        {
            var i = name.IndexOf('/');
            var elem = i < 0 ? name : name[..i];
            if (elem is "" or "." or "..") return false;
            if (i < 0) return true;
            name = name[(i + 1)..];
        }
    }

    /// <summary>filepathlite's <c>Localize</c>: a valid io/fs path as a path of this OS; "invalid path" otherwise.</summary>
    public static string Localize(string path)
    {
        if (!ValidPath(path)) throw ErrInvalidPath();
        if (!s_windows)
        {
            if (path.Contains('\0')) throw ErrInvalidPath();
            return path;
        }
        foreach (var c in path)
        {
            if (c is ':' or '\\' or '\0') throw ErrInvalidPath();
        }
        foreach (var element in path.Split('/'))
        {
            if (IsReservedName(element)) throw ErrInvalidPath();
        }
        return path.Replace('/', '\\');
    }

    /// <summary>filepathlite's <c>IsLocal</c>: a relative path that stays inside the folder it is relative to.</summary>
    public static bool IsLocal(string path)
    {
        if (!s_windows)
        {
            if (IsAbs(path) || path.Length == 0) return false;
            var unixDots = false;
            foreach (var part in path.Split('/'))
            {
                if (part is "." or "..")
                {
                    unixDots = true;
                    break;
                }
            }
            if (unixDots) path = Clean(path);
            return !(path == ".." || path.StartsWith("../", StringComparison.Ordinal));
        }
        if (path.Length == 0) return false;
        if (IsSeparator(path[0])) return false;
        if (path.Contains(':')) return false;
        var hasDots = false;
        for (var p = path; p.Length > 0;)
        {
            var (part, rest, _) = CutPath(p);
            p = rest;
            if (part is "." or "..") hasDots = true;
            if (IsReservedName(part)) return false;
        }
        if (hasDots) path = Clean(path);
        return !(path == ".." || path.StartsWith("..\\", StringComparison.Ordinal));
    }

    /// <summary>filepathlite's Windows <c>isReservedName</c>: a device name (CON, NUL, COM1, CONIN$ ...).</summary>
    static unsafe bool IsReservedName(string name)
    {
        var baseName = name;
        for (var i = 0; i < baseName.Length; i++)
        {
            if (baseName[i] is ':' or '.') baseName = baseName[..i];
        }
        baseName = baseName.TrimEnd(' ');
        if (!IsReservedBaseName(baseName)) return false;
        if (baseName.Length == name.Length) return true;
        if (name.Contains('\0')) return false;
        fixed (char* p = name) return RtlIsDosDeviceName_U(p) > 0;
    }

    static bool IsReservedBaseName(string name)
    {
        if (name.Length == 3 && Ascii3(name) is "CON" or "PRN" or "AUX" or "NUL") return true;
        if (name.Length >= 4)
        {
            var head = Ascii3(name);
            if (head is "COM" or "LPT")
            {
                if (name.Length == 4 && name[3] is >= '1' and <= '9') return true;
                return name[3..] is "\u00b2" or "\u00b3" or "\u00b9";
            }
        }
        if (name.Length == 6 && name[5] == '$' && GoStrings.EqualFold(name, "CONIN$")) return true;
        if (name.Length == 7 && name[6] == '$' && GoStrings.EqualFold(name, "CONOUT$")) return true;
        return false;
    }

    // the first three characters with ASCII letters in upper case (Go's toUpper works on bytes)
    static string Ascii3(string name) => string.Concat(ToUpper(name[0]), ToUpper(name[1]), ToUpper(name[2]));

    [LibraryImport("ntdll.dll")]
    private static unsafe partial uint RtlIsDosDeviceName_U(char* name);
}
