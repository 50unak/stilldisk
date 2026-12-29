namespace Stilldisk.Engine;

/// <summary>
/// Wraps a readable stream and prevents reading past a fixed byte limit.
/// </summary>
internal sealed class BoundedReadStream : Stream
{
    private readonly Stream _inner;
    private readonly long _maxBytes;
    private readonly bool _ownsStream;
    private long _position;
    private bool _disposed;

    public BoundedReadStream(Stream inner, long maxBytes, bool ownsStream = true)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);

        _inner = inner;
        _maxBytes = maxBytes;
        _ownsStream = ownsStream;
    }

    public override bool CanRead => !_disposed && _inner.CanRead;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => _maxBytes;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException("Seeking is not supported on BoundedReadStream.");
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        long remaining = _maxBytes - _position;
        if (remaining <= 0 || buffer.IsEmpty)
        {
            return 0;
        }

        int toRead = (int)Math.Min(buffer.Length, remaining);
        int bytesRead = _inner.Read(buffer[..toRead]);
        if (bytesRead < 0 || bytesRead > toRead)
        {
            throw new IOException(
                $"Underlying stream returned invalid byte count {bytesRead} (expected 0..{toRead}).");
        }

        _position += bytesRead;
        return bytesRead;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        long remaining = _maxBytes - _position;
        if (remaining <= 0 || buffer.IsEmpty)
        {
            return 0;
        }

        int toRead = (int)Math.Min(buffer.Length, remaining);
        int bytesRead = await _inner.ReadAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
        if (bytesRead < 0 || bytesRead > toRead)
        {
            throw new IOException(
                $"Underlying stream returned invalid byte count {bytesRead} (expected 0..{toRead}).");
        }

        _position += bytesRead;
        return bytesRead;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        throw new NotSupportedException("Seeking is not supported on BoundedReadStream.");
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException("Writing is not supported on BoundedReadStream.");
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException("Writing is not supported on BoundedReadStream.");
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        throw new NotSupportedException("Writing is not supported on BoundedReadStream.");
    }

    public override Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        throw new NotSupportedException("Writing is not supported on BoundedReadStream.");
    }

    public override ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("Writing is not supported on BoundedReadStream.");
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing && _ownsStream)
            {
                _inner.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            if (_ownsStream)
            {
                await _inner.DisposeAsync().ConfigureAwait(false);
            }
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }
}
