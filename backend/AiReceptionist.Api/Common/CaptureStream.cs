namespace AiReceptionist.Api.Common;

/// <summary>
/// Sits in front of the response body: everything written passes straight through to the client, and
/// the first <c>limit</c> bytes are also kept for the request log.
///
/// Passing writes through, rather than buffering the whole response and copying it out at the end,
/// keeps streamed responses streaming and keeps memory use bounded however large a response is.
/// </summary>
public sealed class CaptureStream : Stream
{
    private readonly Stream _inner;
    private readonly int _limit;
    private readonly MemoryStream _captured = new();

    public CaptureStream(Stream inner, int limit)
    {
        _inner = inner;
        _limit = Math.Max(0, limit);
    }

    /// <summary>Every byte written, including those past the limit.</summary>
    public long TotalBytes { get; private set; }

    public byte[] CapturedBytes => _captured.ToArray();

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Keep(buffer);
        _inner.Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Keep(buffer.Span);
        return _inner.WriteAsync(buffer, cancellationToken);
    }

    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    // The response stream belongs to the server, so disposing this wrapper leaves it open.
    protected override void Dispose(bool disposing)
    {
        if (disposing) _captured.Dispose();
        base.Dispose(disposing);
    }

    private void Keep(ReadOnlySpan<byte> buffer)
    {
        TotalBytes += buffer.Length;
        var room = _limit - (int)_captured.Length;
        if (room > 0) _captured.Write(buffer[..Math.Min(room, buffer.Length)]);
    }
}
