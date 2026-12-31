using System.Buffers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace SmrutiBase;

/// <summary>
/// Go's server ends an answer when its handler returns, so what a hook or a middleware does after <c>e.next()</c> is done
/// before the client has the whole answer: a client that asks again right away sees it. Kestrel sends what is written at once.
/// Here the answer starts, and its bytes wait in the connection's buffer until the request ends. They go out in one piece.
/// </summary>
internal static class HeldAnswer
{
    public static Task WriteAsync(HttpResponse response, ReadOnlyMemory<byte> body, CancellationToken cancellation = default)
    {
        // a batch item's answer goes into memory, and a compressed one is ended by its middleware
        if (response.HttpContext.Features.Get<IHttpResponseBodyFeature>() is StreamResponseBodyFeature or GzipBody)
            return response.Body.WriteAsync(body, cancellation).AsTask();
        var start = response.StartAsync(cancellation); // its status and headers are fixed from here on
        if (!start.IsCompletedSuccessfully) return AfterStart(start, response, body);
        response.BodyWriter.Write(body.Span);
        return Task.CompletedTask;
    }

    private static async Task AfterStart(Task start, HttpResponse response, ReadOnlyMemory<byte> body)
    {
        await start;
        response.BodyWriter.Write(body.Span);
    }
}
