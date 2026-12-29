using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using SmrutiBase.GoHttp;

namespace SmrutiBase;

/// <summary>
/// A request's query values as Go's <c>url.ParseQuery</c> reads them: names keep their letter case (<c>?PerPage=1</c> is
/// not <c>perPage</c>), and a part with a broken escape or an unescaped ";" is left out. ASP.NET Core's own reader finds a
/// name in any letter case and takes such parts as they are. Everything that asks <c>Request.Query</c> gets these: the
/// API's parameters, the rules' <c>@request.query</c>, and hooks.
/// </summary>
internal sealed class GoQuery(string query) : IQueryFeature
{
    private IQueryCollection? _values;

    /// <summary>Puts this reader in the place of ASP.NET Core's, when the request has a query at all.</summary>
    public static void Use(HttpContext ctx)
    {
        if (ctx.Request.QueryString.Value is { Length: > 1 } query) ctx.Features.Set<IQueryFeature>(new GoQuery(query));
    }

    public IQueryCollection Query
    {
        get => _values ??= new QueryCollection(GoUrlValues.ParseQuery(GoStr.FromText(query[1..]), out _).Values
            .ToDictionary(x => x.Key, x => new StringValues([.. x.Value]), StringComparer.Ordinal));
        set => _values = value;
    }
}
