using System.IO.Compression;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Http.Features;

namespace SmrutiBase;

/// <summary>
/// The answer's body while <see cref="Apis.Gzip"/> compresses it (PocketBase's gzipResponseWriter): the first bytes
/// written set <c>Content-Encoding: gzip</c> and drop the length, so an answer without a body (204, a redirect) stays as
/// it is.
/// </summary>
internal sealed class GzipBody(HttpContext ctx, IHttpResponseBodyFeature inner) : Stream, IHttpResponseBodyFeature
{
    private GZipStream? _gzip;
    private PipeWriter? _writer;

    public Stream Stream => this;

    public PipeWriter Writer => _writer ??= PipeWriter.Create(this, new StreamPipeWriterOptions(leaveOpen: true));

    /// <summary>The headers of a compressed answer (the one to HEAD has only these).</summary>
    public void Announce()
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.Headers.ContentEncoding = "gzip";
        ctx.Response.Headers.Remove("Content-Length");
    }

    private GZipStream Gzip
    {
        get
        {
            if (_gzip is not null) return _gzip;
            Announce();
            return _gzip = new GZipStream(inner.Stream, CompressionLevel.Optimal, leaveOpen: true);
        }
    }

    public override void Write(byte[] buffer, int offset, int count) => Gzip.Write(buffer, offset, count);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Gzip.WriteAsync(buffer, offset, count, cancellationToken);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        Gzip.WriteAsync(buffer, cancellationToken);

    // Go's Flush compresses from here on, as it can't know how much more comes.
    public override void Flush() => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        await Gzip.FlushAsync(cancellationToken);
        await inner.Stream.FlushAsync(cancellationToken);
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _ = Gzip;
        return inner.StartAsync(cancellationToken);
    }

    public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) =>
        SendFileFallback.SendFileAsync(this, path, offset, count, cancellationToken);

    public void DisableBuffering() => inner.DisableBuffering();

    public async Task CompleteAsync()
    {
        await FinishAsync();
        await inner.CompleteAsync();
    }

    /// <summary>Writes the end of the compressed data, if any was written.</summary>
    public async Task FinishAsync()
    {
        if (_writer is { } writer)
        {
            _writer = null;
            await writer.CompleteAsync();
        }
        if (_gzip is { } gzip)
        {
            await gzip.DisposeAsync();
            _gzip = null;
        }
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
