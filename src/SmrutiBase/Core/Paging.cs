using Microsoft.AspNetCore.Http;

namespace SmrutiBase;

/// <summary>
/// The page a list request asks for, read as PocketBase's search.Provider reads it: Go's strconv for the numbers, whose
/// errors refuse the request; a page below 1 is the first one, a page size below 1 the default one (30), 1,000 at most.
/// </summary>
internal readonly record struct Paging(long Page, int PerPage, bool SkipTotal)
{
    private const int DefaultPerPage = 30, MaxPerPage = 1000;

    /// <summary>Reads skipTotal, page and perPage; throws a <see cref="FilterException"/> with Go's text.</summary>
    public static Paging Of(IQueryCollection q)
    {
        var skip = false;
        if (Req.First(q["skipTotal"]) is { Length: > 0 } raw)
            skip = GoCast.ParseBool(raw) ?? throw new FilterException($"strconv.ParseBool: parsing {Go.Quote(raw)}: invalid syntax");
        var page = Number(Req.First(q["page"]));
        var perPage = Number(Req.First(q["perPage"]));
        return new(Math.Max(1, page), perPage <= 0 ? DefaultPerPage : (int)Math.Min(perPage, MaxPerPage), skip);
    }

    // strconv.Atoi; nothing sent is 0
    private static long Number(string s)
    {
        if (s.Length == 0) return 0;
        var digits = s[0] is '+' or '-' ? s.AsSpan(1) : s;
        if (digits.Length == 0 || digits.IndexOfAnyExceptInRange('0', '9') >= 0) throw new FilterException($"strconv.Atoi: parsing {Go.Quote(s)}: invalid syntax");
        return long.TryParse(s, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n
            : throw new FilterException($"strconv.Atoi: parsing {Go.Quote(s)}: value out of range");
    }

    /// <summary>The rows before the page. A product past 64 bits wraps as in Go, and SQLite takes a negative offset for none.</summary>
    public long Offset => unchecked(PerPage * (Page - 1));

    public long Pages(long total) => SkipTotal ? -1 : (total + PerPage - 1) / PerPage;

    /// <summary>The page number for the result a program's hook sees, whose type is an int.</summary>
    public int ShortPage => (int)Math.Min(Page, int.MaxValue);

    /// <summary>The number to answer: the one the hooks left, or the whole number of a page past an int.</summary>
    public long Answer(int page) => page == ShortPage ? Page : page;
}
