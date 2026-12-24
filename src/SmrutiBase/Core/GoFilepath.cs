using System.Runtime.InteropServices;
using System.Text;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>
/// Go's <c>path/filepath</c> (with <c>internal/filepathlite</c>, Go 1.27.5) for the OS the program runs on: on
/// Windows both slashes separate, the volume name is a drive letter ("C:"), a UNC prefix ("\\host\share") or a
/// device path ("\\.\x", "\\?\C:"), and results use backslashes. Used by goja_nodejs's <c>require</c>, PocketBase's
/// jsvm plugin and the scripts' <c>$filepath</c>. Go works on a string's bytes; the separators, dots and colons it
/// looks at are ASCII, so working on UTF-16 text gives the same results, except <see cref="Match(string, string)"/>, which works on
/// the UTF-8 bytes as Go does.
/// </summary>
internal static partial class GoFilepath
{
    static readonly bool s_windows = OperatingSystem.IsWindows();

    public static char Separator => s_windows ? '\\' : '/';

    public static char ListSeparator => s_windows ? ';' : ':';

    public static bool IsSeparator(char c) => c == '/' || (s_windows && c == '\\');

    /// <summary>fs.SkipDir: a walk function's answer that skips the directory.</summary>
    public static readonly GoNetError SkipDir = new("skip this directory");

    /// <summary>fs.SkipAll: a walk function's answer that ends the walk.</summary>
    public static readonly GoNetError SkipAll = new("skip everything and stop the walk");

    /// <summary>filepath.ErrBadPattern.</summary>
    public static readonly GoNetError ErrBadPattern = new("syntax error in pattern");

    public static string FromSlash(string path) => s_windows ? path.Replace('/', '\\') : path;

    public static string ToSlash(string path) => s_windows ? path.Replace('\\', '/') : path;

    // ---- volume names (filepathlite's volumeNameLen) -----------------------------------------------------------------

    /// <summary>The length of the volume name at the start of <paramref name="path"/> (0 on Unix).</summary>
    public static int VolumeNameLength(string path)
    {
        if (!s_windows) return 0;
        if (path.Length >= 2 && path[1] == ':') return 2;
        if (path.Length == 0 || !IsSeparator(path[0])) return 0;
        if (HasPrefixFold(path, @"\\.") || HasPrefixFold(path, @"\\?") || HasPrefixFold(path, @"\??"))
        {
            if (path.Length == 3) return 3;
            if (HasPrefixFold(path[4..], "UNC")) return ValidVolumeNameLength(path, UncLength(path, @"\\.\UNC\".Length));
            var (_, rest, ok) = CutPath(path[4..]);
            if (!ok) return ValidVolumeNameLength(path, path.Length);
            return ValidVolumeNameLength(path, path.Length - rest.Length - 1);
        }
        if (path.Length >= 2 && IsSeparator(path[1])) return ValidVolumeNameLength(path, UncLength(path, 2));
        return 0;
    }

    static int ValidVolumeNameLength(string path, int n)
    {
        for (var p = path[..n]; p.Length > 0;)
        {
            (var part, p, _) = CutPath(p);
            if (part == "..") return 0;
        }
        return n;
    }

    // filepathlite's pathHasPrefixFold: a separator in the prefix matches either separator, letters ignore case,
    // and the prefix must end at a separator or the end
    static bool HasPrefixFold(string s, string prefix)
    {
        if (s.Length < prefix.Length) return false;
        for (var i = 0; i < prefix.Length; i++)
        {
            if (IsSeparator(prefix[i]))
            {
                if (!IsSeparator(s[i])) return false;
            }
            else if (ToUpper(prefix[i]) != ToUpper(s[i])) return false;
        }
        return s.Length <= prefix.Length || IsSeparator(s[prefix.Length]);
    }

    static char ToUpper(char c) => c is >= 'a' and <= 'z' ? (char)(c - 32) : c;

    static int UncLength(string path, int prefixLength)
    {
        var count = 0;
        for (var i = prefixLength; i < path.Length; i++)
        {
            if (!IsSeparator(path[i])) continue;
            if (++count == 2) return i;
        }
        return path.Length;
    }

    static (string Before, string After, bool Found) CutPath(string path)
    {
        for (var i = 0; i < path.Length; i++)
            if (IsSeparator(path[i])) return (path[..i], path[(i + 1)..], true);
        return (path, "", false);
    }

    public static string VolumeName(string path) => FromSlash(path[..VolumeNameLength(path)]);

    public static bool IsAbs(string path)
    {
        if (!s_windows) return path.StartsWith('/');
        var l = VolumeNameLength(path);
        if (l == 0) return false;
        if (IsSeparator(path[0]) && IsSeparator(path[1])) return true;
        path = path[l..];
        return path.Length > 0 && IsSeparator(path[0]);
    }

    // ---- Clean -------------------------------------------------------------------------------------------------------

    // filepathlite's lazybuf: the output is the input's prefix until it first differs, then a buffer of the input's
    // length (what was cut off it stays in the buffer, and postClean looks at the whole buffer, as Go's does)
    sealed class LazyBuf(string path, string volAndPath, int volLen)
    {
        public char[]? Buf;
        public int W;

        public char Index(int i) => Buf is not null ? Buf[i] : path[i];

        public void Append(char c)
        {
            if (Buf is null)
            {
                if (W < path.Length && path[W] == c)
                {
                    W++;
                    return;
                }
                Buf = new char[path.Length];
                path.CopyTo(0, Buf, 0, W);
            }
            Buf[W++] = c;
        }

        public void Prepend(params char[] prefix)
        {
            var b = Buf ?? [];
            var n = new char[b.Length + prefix.Length];
            prefix.CopyTo(n, 0);
            b.CopyTo(n, prefix.Length);
            Buf = n;
            W += prefix.Length;
        }

        public override string ToString() => Buf is null ? volAndPath[..(volLen + W)] : volAndPath[..volLen] + new string(Buf, 0, W);

        public int VolLen => volLen;
    }

    /// <summary>Go's <c>filepath.Clean</c>: the shortest equivalent path, by lexical processing only.</summary>
    public static string Clean(string path)
    {
        var originalPath = path;
        var volLen = VolumeNameLength(path);
        path = path[volLen..];
        if (path.Length == 0)
        {
            if (volLen > 1 && IsSeparator(originalPath[0]) && IsSeparator(originalPath[1])) return FromSlash(originalPath);
            return originalPath + ".";
        }
        var rooted = IsSeparator(path[0]);
        var n = path.Length;
        var o = new LazyBuf(path, originalPath, volLen);
        int r = 0, dotdot = 0;
        if (rooted)
        {
            o.Append(Separator);
            r = dotdot = 1;
        }
        while (r < n)
        {
            if (IsSeparator(path[r])) r++;
            else if (path[r] == '.' && (r + 1 == n || IsSeparator(path[r + 1]))) r++;
            else if (path[r] == '.' && path[r + 1] == '.' && (r + 2 == n || IsSeparator(path[r + 2])))
            {
                r += 2;
                if (o.W > dotdot)
                {
                    o.W--;
                    while (o.W > dotdot && !IsSeparator(o.Index(o.W))) o.W--;
                }
                else if (!rooted)
                {
                    if (o.W > 0) o.Append(Separator);
                    o.Append('.');
                    o.Append('.');
                    dotdot = o.W;
                }
            }
            else
            {
                if ((rooted && o.W != 1) || (!rooted && o.W != 0)) o.Append(Separator);
                for (; r < n && !IsSeparator(path[r]); r++) o.Append(path[r]);
            }
        }
        if (o.W == 0) o.Append('.');
        if (s_windows) PostClean(o);
        return FromSlash(o.ToString());
    }

    // filepathlite's postClean on Windows: a relative path whose first element holds a colon gets ".\" in front, so
    // it can't become a drive; a path starting "\??" gets "\." in front
    static void PostClean(LazyBuf o)
    {
        if (o.VolLen != 0 || o.Buf is null) return;
        foreach (var c in o.Buf)
        {
            if (IsSeparator(c)) break;
            if (c == ':')
            {
                o.Prepend('.', Separator);
                return;
            }
        }
        if (o.Buf.Length >= 3 && IsSeparator(o.Buf[0]) && o.Buf[1] == '?' && o.Buf[2] == '?') o.Prepend(Separator, '.');
    }

    // ---- Join, Split, Base, Dir, Ext ---------------------------------------------------------------------------------

    /// <summary>Go's <c>filepath.Join</c>: the non-empty elements joined with the separator, then cleaned.</summary>
    public static string Join(params string[] elements)
    {
        if (!s_windows)
        {
            for (var i = 0; i < elements.Length; i++)
                if (elements[i].Length > 0) return Clean(string.Join('/', elements[i..]));
            return "";
        }
        var b = new StringBuilder();
        var last = '\0';
        foreach (var element in elements)
        {
            var e = element;
            if (b.Length == 0) { }
            else if (IsSeparator(last))
            {
                var k = 0;
                while (k < e.Length && IsSeparator(e[k])) k++;
                e = e[k..];
                // don't let a leading "\\" and "??" make a "\??\" prefix
                if (b.Length == 1 && e.StartsWith("??", StringComparison.Ordinal) && (e.Length == 2 || IsSeparator(e[2]))) b.Append(@".\");
            }
            else if (last == ':') { }
            else
            {
                b.Append('\\');
                last = '\\';
            }
            if (e.Length > 0)
            {
                b.Append(e);
                last = e[^1];
            }
        }
        return b.Length == 0 ? "" : Clean(b.ToString());
    }

    /// <summary>Go's <c>filepath.Split</c>: the directory with its trailing separator, and the file name.</summary>
    public static (string Dir, string File) Split(string path)
    {
        var vol = VolumeName(path);
        var i = path.Length - 1;
        while (i >= vol.Length && !IsSeparator(path[i])) i--;
        return (path[..(i + 1)], path[(i + 1)..]);
    }

    /// <summary>Go's <c>filepath.SplitList</c>: a PATH-like list (";" with quotes on Windows, ":" elsewhere).</summary>
    public static List<string> SplitList(string path)
    {
        if (path.Length == 0) return [];
        if (!s_windows) return [.. path.Split(':')];
        var list = new List<string>();
        var start = 0;
        var quo = false;
        for (var i = 0; i < path.Length; i++)
        {
            if (path[i] == '"') quo = !quo;
            else if (path[i] == ';' && !quo)
            {
                list.Add(path[start..i]);
                start = i + 1;
            }
        }
        list.Add(path[start..]);
        for (var i = 0; i < list.Count; i++) list[i] = list[i].Replace("\"", "");
        return list;
    }

    /// <summary>Go's <c>filepath.Dir</c>: all but the last element, cleaned.</summary>
    public static string Dir(string path)
    {
        var vol = VolumeName(path);
        var i = path.Length - 1;
        while (i >= vol.Length && !IsSeparator(path[i])) i--;
        var dir = Clean(path[vol.Length..(i + 1)]);
        if (dir == "." && vol.Length > 2) return vol;
        return vol + dir;
    }

    /// <summary>Go's <c>filepath.Base</c>: the last element, without trailing separators.</summary>
    public static string Base(string path)
    {
        if (path.Length == 0) return ".";
        while (path.Length > 0 && IsSeparator(path[^1])) path = path[..^1];
        path = path[VolumeName(path).Length..];
        var i = path.Length - 1;
        while (i >= 0 && !IsSeparator(path[i])) i--;
        if (i >= 0) path = path[(i + 1)..];
        return path.Length == 0 ? Separator.ToString() : path;
    }

    /// <summary>Go's <c>filepath.Ext</c>: the extension of the last element, with its dot, or "".</summary>
    public static string Ext(string path)
    {
        for (var i = path.Length - 1; i >= 0 && !IsSeparator(path[i]); i--)
            if (path[i] == '.') return path[i..];
        return "";
    }

    /// <summary>
    /// Go's <c>filepath.Abs</c>: on Windows the full path GetFullPathNameW gives (syscall.FullPath: short 8.3 names stay
    /// as given, which .NET's Path.GetFullPath would make long), cleaned; elsewhere the path joined to the working
    /// directory when relative, cleaned. syscall.FullPath's error (a NUL in the path, or the API's) is thrown as Go's errno.
    /// </summary>
    public static string Abs(string path)
    {
        if (s_windows)
        {
            if (path.Length == 0) path = ".";
            if (GoWin.HasNul(path)) throw GoOs.EInval();
            return Clean(GoWin.FullPath(path, out var error) ?? throw GoErrno.Of(error));
        }
        return IsAbs(path) ? Clean(path) : Join(Directory.GetCurrentDirectory(), path);
    }

    // ---- Rel ---------------------------------------------------------------------------------------------------------

    static bool SameWord(string a, string b) => s_windows ? GoStrings.EqualFold(a, b) : a == b;

    /// <summary>Go's <c>filepath.Rel</c>; its error is Go's errors.New text.</summary>
    public static string Rel(string basePath, string targPath)
    {
        var baseVol = VolumeName(basePath);
        var targVol = VolumeName(targPath);
        var b = Clean(basePath);
        var t = Clean(targPath);
        if (SameWord(t, b)) return ".";
        b = b[baseVol.Length..];
        t = t[targVol.Length..];
        if (b == ".") b = "";
        else if (b.Length == 0 && VolumeNameLength(baseVol) > 2) b = Separator.ToString();
        var baseSlashed = b.Length > 0 && b[0] == Separator;
        var targSlashed = t.Length > 0 && t[0] == Separator;
        if (baseSlashed != targSlashed || !SameWord(baseVol, targVol))
            throw new GoNetError(GoStr.FromText("Rel: can't make " + targPath + " relative to " + basePath));
        int bl = b.Length, tl = t.Length, b0 = 0, bi = 0, t0 = 0, ti = 0;
        while (true)
        {
            while (bi < bl && b[bi] != Separator) bi++;
            while (ti < tl && t[ti] != Separator) ti++;
            if (!SameWord(t[t0..ti], b[b0..bi])) break;
            if (bi < bl) bi++;
            if (ti < tl) ti++;
            b0 = bi;
            t0 = ti;
        }
        if (b[b0..bi] == "..") throw new GoNetError(GoStr.FromText("Rel: can't make " + targPath + " relative to " + basePath));
        if (b0 != bl)
        {
            var seps = 0;
            for (var i = b0; i < bl; i++) if (b[i] == Separator) seps++;
            var sb = new StringBuilder("..");
            for (var i = 0; i < seps; i++) sb.Append(Separator).Append("..");
            if (t0 != tl) sb.Append(Separator).Append(t, t0, tl - t0);
            return Clean(sb.ToString());
        }
        return t[t0..];
    }

    // ---- Match and Glob ----------------------------------------------------------------------------------------------

    /// <summary>Go's <c>filepath.Match</c> on the UTF-8 bytes of the pattern and name; a bad pattern throws <see cref="ErrBadPattern"/>.</summary>
    public static bool Match(string pattern, string name) => Match(Encoding.UTF8.GetBytes(pattern), Encoding.UTF8.GetBytes(name), s_windows);

    /// <summary>
    /// Go's <c>path.Match</c> (what io/fs's Glob uses): as <see cref="Match(string, string)"/> with '/' as the separator
    /// and '\' as the escape character on every OS; a bad pattern throws <see cref="ErrBadPattern"/>.
    /// </summary>
    public static bool PathMatch(string pattern, string name) => Match(Encoding.UTF8.GetBytes(pattern), Encoding.UTF8.GetBytes(name), false);

    // win: filepath's rules on Windows ('\' is the separator, no escapes); otherwise '/' and '\' escapes
    static bool Match(ReadOnlySpan<byte> pattern, ReadOnlySpan<byte> name, bool win)
    {
        var sep = (byte)(win ? '\\' : '/');
    Pattern:
        while (pattern.Length > 0)
        {
            var star = ScanChunk(pattern, out var chunk, out var rest, win);
            pattern = rest;
            if (star && chunk.Length == 0) return name.IndexOf(sep) < 0;
            var ok = MatchChunk(chunk, name, out var t, out var err, win);
            if (ok && (t.Length == 0 || pattern.Length > 0))
            {
                name = t;
                continue;
            }
            if (err) throw ErrBadPattern;
            if (star)
            {
                for (var i = 0; i < name.Length && name[i] != sep; i++)
                {
                    var ok2 = MatchChunk(chunk, name[(i + 1)..], out var t2, out var err2, win);
                    if (ok2)
                    {
                        if (pattern.Length == 0 && t2.Length > 0) continue;
                        name = t2;
                        goto Pattern;
                    }
                    if (err2) throw ErrBadPattern;
                }
            }
            return false;
        }
        return name.Length == 0;
    }

    // filepath's scanChunk: whether stars came first, the chunk up to the next star outside a range, and the rest
    static bool ScanChunk(ReadOnlySpan<byte> pattern, out ReadOnlySpan<byte> chunk, out ReadOnlySpan<byte> rest, bool win)
    {
        var star = false;
        while (pattern.Length > 0 && pattern[0] == '*')
        {
            pattern = pattern[1..];
            star = true;
        }
        var inrange = false;
        for (var i = 0; i < pattern.Length; i++)
        {
            switch (pattern[i])
            {
                case (byte)'\\':
                    if (!win && i + 1 < pattern.Length) i++;
                    break;
                case (byte)'[':
                    inrange = true;
                    break;
                case (byte)']':
                    inrange = false;
                    break;
                case (byte)'*':
                    if (!inrange)
                    {
                        chunk = pattern[..i];
                        rest = pattern[i..];
                        return star;
                    }
                    break;
            }
        }
        chunk = pattern;
        rest = [];
        return star;
    }

    // filepath's matchChunk: whether the chunk matches the start of s (rest: what is left of s); err for a bad pattern
    static bool MatchChunk(ReadOnlySpan<byte> chunk, ReadOnlySpan<byte> s, out ReadOnlySpan<byte> rest, out bool err, bool win)
    {
        rest = [];
        err = false;
        var failed = false;
        var sep = (byte)(win ? '\\' : '/');
        while (chunk.Length > 0)
        {
            failed = failed || s.Length == 0;
            switch (chunk[0])
            {
                case (byte)'[':
                {
                    var r = 0;
                    if (!failed)
                    {
                        var n = DecodeRune(s, out r);
                        s = s[n..];
                    }
                    chunk = chunk[1..];
                    var negated = false;
                    if (chunk.Length > 0 && chunk[0] == '^')
                    {
                        negated = true;
                        chunk = chunk[1..];
                    }
                    var match = false;
                    var nrange = 0;
                    while (true)
                    {
                        if (chunk.Length > 0 && chunk[0] == ']' && nrange > 0)
                        {
                            chunk = chunk[1..];
                            break;
                        }
                        if (!GetEsc(ref chunk, out var lo, win))
                        {
                            err = true;
                            return false;
                        }
                        var hi = lo;
                        if (chunk[0] == '-')
                        {
                            chunk = chunk[1..];
                            if (!GetEsc(ref chunk, out hi, win))
                            {
                                err = true;
                                return false;
                            }
                        }
                        match = match || (lo <= r && r <= hi);
                        nrange++;
                    }
                    failed = failed || match == negated;
                    break;
                }
                case (byte)'?':
                    if (!failed)
                    {
                        failed = s[0] == sep;
                        var n = DecodeRune(s, out _);
                        s = s[n..];
                    }
                    chunk = chunk[1..];
                    break;
                default:
                    if (chunk[0] == '\\' && !win)
                    {
                        chunk = chunk[1..];
                        if (chunk.Length == 0)
                        {
                            err = true;
                            return false;
                        }
                    }
                    if (!failed)
                    {
                        failed = chunk[0] != s[0];
                        s = s[1..];
                    }
                    chunk = chunk[1..];
                    break;
            }
        }
        if (failed) return false;
        rest = s;
        return true;
    }

    // filepath's getEsc: one possibly escaped character of a range; false for a bad pattern
    static bool GetEsc(ref ReadOnlySpan<byte> chunk, out int r, bool win)
    {
        r = 0;
        if (chunk.Length == 0 || chunk[0] == '-' || chunk[0] == ']') return false;
        if (chunk[0] == '\\' && !win)
        {
            chunk = chunk[1..];
            if (chunk.Length == 0) return false;
        }
        var n = DecodeRune(chunk, out r);
        var bad = r == 0xFFFD && n == 1;
        chunk = chunk[n..];
        return !bad && chunk.Length > 0;
    }

    // utf8.DecodeRuneInString: the rune and its length (U+FFFD and 1 for a bad byte)
    static int DecodeRune(ReadOnlySpan<byte> s, out int r)
    {
        if (Rune.DecodeFromUtf8(s, out var rune, out var n) == System.Buffers.OperationStatus.Done)
        {
            r = rune.Value;
            return n;
        }
        r = 0xFFFD;
        return 1;
    }

    /// <summary>
    /// Go's <c>filepath.Glob</c>: the names matching the pattern, sorted per folder, or null when none match; a bad
    /// pattern throws <see cref="ErrBadPattern"/>. A pattern without meta characters is returned as given when Lstat
    /// finds it. I/O errors are ignored, as in Go.
    /// </summary>
    public static List<string>? Glob(string pattern) => GlobWithLimit(pattern, 0);

    static List<string>? GlobWithLimit(string pattern, int depth)
    {
        const int pathSeparatorsLimit = 10000;
        if (depth == pathSeparatorsLimit) throw ErrBadPattern;
        Match(pattern, "");
        if (!HasMeta(pattern))
        {
            try
            {
                GoOs.LstatInfo(pattern);
            }
            catch (GoNetError)
            {
                return null;
            }
            return [pattern];
        }
        var (dir, file) = Split(pattern);
        var volumeLen = 0;
        if (s_windows) (volumeLen, dir) = CleanGlobPathWindows(dir);
        else dir = CleanGlobPath(dir);
        if (!HasMeta(dir[volumeLen..])) return GlobDir(dir, file, null);
        // prevent infinite recursion (go.dev/issue/15879)
        if (dir == pattern) throw ErrBadPattern;
        var m = GlobWithLimit(dir, depth + 1);
        List<string>? matches = null;
        if (m is null) return null;
        foreach (var d in m) matches = GlobDir(d, file, matches);
        return matches;
    }

    static string CleanGlobPath(string path) => path switch
    {
        "" => ".",
        "/" => path,
        _ => path[..^1],
    };

    static (int, string) CleanGlobPathWindows(string path)
    {
        var vollen = VolumeNameLength(path);
        if (path.Length == 0) return (0, ".");
        if (vollen + 1 == path.Length && IsSeparator(path[^1])) return (vollen + 1, path);
        if (vollen == path.Length && path.Length == 2) return (vollen, path + ".");
        if (vollen >= path.Length) vollen = path.Length - 1;
        return (vollen, path[..^1]);
    }

    // filepath's glob: the names in dir matching pattern, appended to matches; a folder that can't be read is skipped
    static List<string>? GlobDir(string dir, string pattern, List<string>? matches)
    {
        GoFileStat fi;
        try
        {
            fi = GoOs.StatInfo(dir);
        }
        catch (GoNetError)
        {
            return matches;
        }
        if (!fi.IsDir()) return matches;
        List<string> names;
        try
        {
            using var d = GoOs.OpenRead(dir);
            names = ReadNamesIgnoringError(d);
        }
        catch (GoNetError)
        {
            return matches;
        }
        names.Sort(GoOs.StringOrder);
        foreach (var n in names)
        {
            if (Match(pattern, n)) (matches ??= []).Add(Join(dir, n));
        }
        return matches;
    }

    // Readdirnames(-1) whose error is dropped (Go keeps the names read before it, which are none here)
    static List<string> ReadNamesIgnoringError(GoFile d)
    {
        try
        {
            return d.ReadDirNames(-1);
        }
        catch (GoNetError)
        {
            return [];
        }
    }

    static bool HasMeta(string path) => path.AsSpan().IndexOfAny(s_windows ? "*?[" : "*?[\\") >= 0;

    // ---- Walk and WalkDir --------------------------------------------------------------------------------------------

    /// <summary>
    /// Go's <c>filepath.Walk</c>: <paramref name="fn"/> gets each path, its Lstat info (null when Lstat failed) and
    /// the error reading it; what it returns decides the walk (<see cref="SkipDir"/>, <see cref="SkipAll"/>, or an
    /// error that ends it). Folders are read in name order.
    /// </summary>
    public static Exception? Walk(string root, Func<string, GoFileStat?, Exception?, Exception?> fn)
    {
        Exception? err;
        GoFileStat? info = null;
        try
        {
            info = GoOs.LstatInfo(root);
            err = null;
        }
        catch (GoNetError e)
        {
            err = e;
        }
        err = err is not null ? fn(root, null, err) : WalkCore(root, info!, fn);
        return ReferenceEquals(err, SkipDir) || ReferenceEquals(err, SkipAll) ? null : err;
    }

    static Exception? WalkCore(string path, GoFileStat info, Func<string, GoFileStat?, Exception?, Exception?> fn)
    {
        if (!info.IsDir()) return fn(path, info, null);
        List<string>? names = null;
        Exception? err = null;
        try
        {
            names = ReadDirNamesSorted(path);
        }
        catch (GoNetError e)
        {
            err = e;
        }
        var err1 = fn(path, info, err);
        if (err is not null || err1 is not null) return err1;
        foreach (var name in names!)
        {
            var filename = Join(path, name);
            GoFileStat? fileInfo = null;
            Exception? lerr = null;
            try
            {
                fileInfo = GoOs.LstatInfo(filename);
            }
            catch (GoNetError e)
            {
                lerr = e;
            }
            if (lerr is not null)
            {
                var e2 = fn(filename, null, lerr);
                if (e2 is not null && !ReferenceEquals(e2, SkipDir)) return e2;
            }
            else
            {
                var e3 = WalkCore(filename, fileInfo!, fn);
                if (e3 is not null && (!fileInfo!.IsDir() || !ReferenceEquals(e3, SkipDir))) return e3;
            }
        }
        return null;
    }

    // filepath's readDirNames: os.Open, Readdirnames(-1), sorted
    static List<string> ReadDirNamesSorted(string dirname)
    {
        List<string> names;
        using (var f = GoOs.OpenRead(dirname)) names = f.ReadDirNames(-1);
        names.Sort(GoOs.StringOrder);
        return names;
    }

    /// <summary>
    /// Go's <c>filepath.WalkDir</c>: as <see cref="Walk"/>, with directory entries instead of Lstat infos (the
    /// root's entry is made from its Lstat info), and the callback called a second time for a folder that can't be read.
    /// </summary>
    public static Exception? WalkDir(string root, Func<string, GoDirEntry?, Exception?, Exception?> fn)
    {
        Exception? err;
        GoFileStat? info = null;
        try
        {
            info = GoOs.LstatInfo(root);
            err = null;
        }
        catch (GoNetError e)
        {
            err = e;
        }
        err = err is not null ? fn(root, null, err) : WalkDirCore(root, new GoDirEntry(info!), fn);
        return ReferenceEquals(err, SkipDir) || ReferenceEquals(err, SkipAll) ? null : err;
    }

    static Exception? WalkDirCore(string path, GoDirEntry d, Func<string, GoDirEntry?, Exception?, Exception?> fn)
    {
        var err = fn(path, d, null);
        if (err is not null || !d.IsDir)
        {
            if (ReferenceEquals(err, SkipDir) && d.IsDir) err = null;
            return err;
        }
        List<GoDirEntry> dirs = [];
        try
        {
            dirs = GoOs.ReadDir(path);
        }
        catch (GoNetError e)
        {
            err = fn(path, d, e);
            if (err is not null)
            {
                if (ReferenceEquals(err, SkipDir) && d.IsDir) err = null;
                return err;
            }
        }
        foreach (var d1 in dirs)
        {
            var path1 = Join(path, d1.Name);
            var e1 = WalkDirCore(path1, d1, fn);
            if (e1 is not null)
            {
                if (ReferenceEquals(e1, SkipDir)) break;
                return e1;
            }
        }
        return null;
    }

    // ---- EvalSymlinks ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Go's <c>filepath.EvalSymlinks</c> where it succeeds: the path with every symbolic link in it resolved, cleaned;
    /// null when a part of it doesn't exist (Go returns an error then).
    /// </summary>
    public static string? EvalSymlinks(string path)
    {
        try
        {
            var full = Clean(path);
            if (!File.Exists(full) && !Directory.Exists(full)) return null;
            var vol = VolumeName(full);
            var rest = full[vol.Length..];
            var current = vol + (rest.Length > 0 && IsSeparator(rest[0]) ? Separator.ToString() : "");
            var parts = rest.Split(s_windows ? ['\\', '/'] : ['/'], StringSplitOptions.RemoveEmptyEntries);
            var changed = false;
            foreach (var part in parts)
            {
                current = current.Length == 0 || IsSeparator(current[^1]) || (s_windows && current.EndsWith(':')) ? current + part : current + Separator + part;
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (info.LinkTarget is null) continue;
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null) return null;
                current = target.FullName;
                changed = true;
            }
            var resolved = changed ? Clean(current) : full;
            return s_windows ? ToNorm(resolved) : resolved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Go's <c>toNorm</c>, the last step of <c>EvalSymlinks</c> on Windows: a drive letter in upper case and every
    /// other part of the path as the disk writes it (Go reads each name with <c>FindFirstFile</c>); ".." parts and
    /// what comes before them stay as given. Null when a part can't be found.
    /// </summary>
    static string? ToNorm(string path)
    {
        if (path.Length == 0) return path;
        var volume = VolumeName(path);
        if (volume.Length <= 2) volume = volume.ToUpperInvariant();
        path = path[VolumeName(path).Length..];
        if (path is "" or "." or "\\") return volume + path;
        var norm = "";
        while (true)
        {
            var i = path.LastIndexOf('\\');
            if (path[(i + 1)..] == "..")
            {
                norm = path + "\\" + norm;
                break;
            }
            var name = DiskName(volume + path);
            if (name is null) return null;
            norm = name + "\\" + norm;
            if (i == -1) break;
            if (i == 0)
            {
                norm = "\\" + norm;
                break;
            }
            path = path[..i];
        }
        return volume + norm[..^1];
    }

    // Go's normBase: the name of the last part of the path as stored on disk, read with FindFirstFile. FindFirstFile
    // also matches a part's 8.3 short name and gives its long name ("RUNNER~1" gives "runneradmin"); .NET's directory
    // listing matches long names only, so it found nothing for such a path. Null when the part isn't found.
    static unsafe string? DiskName(string path)
    {
        if (!s_windows) return null;
        Win32FindData data;
        var handle = FindFirstFileW(path, &data);
        if (handle == -1) return null;
        FindClose(handle);
        return new string(data.FileName);
    }

    // WIN32_FIND_DATAW (minwinbase.h): FILETIME is two DWORDs, so every member before the names is a uint.
    [StructLayout(LayoutKind.Sequential)]
    unsafe struct Win32FindData
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh, LastAccessTimeLow, LastAccessTimeHigh, LastWriteTimeLow, LastWriteTimeHigh;
        public uint FileSizeHigh, FileSizeLow, Reserved0, Reserved1;
        public fixed char FileName[260];
        public fixed char AlternateFileName[14];
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial nint FindFirstFileW(string fileName, Win32FindData* findFileData);

    [LibraryImport("kernel32.dll")]
    private static partial int FindClose(nint findFile);
}
