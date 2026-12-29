namespace Stilldisk.Engine;

/// <summary>
/// Buffers reads from a stream so every underlying read request uses a sector-aligned length.
/// </summary>
internal sealed class SectorAlignedReadStream : Stream
{
    public const int DefaultBufferSizeBytes = 1024 * 1024;

    private readonly Stream _inner;
    private readonly int _sectorSizeBytes;
    private readonly byte[] _buffer;
    private readonly bool _ownsStream;
    private int _bufferOffset;
    private int _bufferCount;
    private long _position;
    private bool _disposed;

    public SectorAlignedReadStream(
        Stream inner,
        int sectorSizeBytes,
        int bufferSizeBytes = DefaultBufferSizeBytes,
        bool ownsStream = true)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sectorSizeBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSizeBytes, sectorSizeBytes);

        if (bufferSizeBytes % sectorSizeBytes != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bufferSizeBytes),
                bufferSizeBytes,
                $"Buffer size must be a multiple of sector size ({sectorSizeBytes}).");
        }

        _inner = inner;
        _sectorSizeBytes = sectorSizeBytes;
        _buffer = new byte[bufferSizeBytes];
        _ownsStream = ownsStream;
    }

    public int SectorSizeBytes => _sectorSizeBytes;

    public int AlignedBufferSizeBytes => _buffer.Length;

    public override bool CanRead => !_disposed && _inner.CanRead;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException("Length is not supported on SectorAlignedReadStream.");

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException("Seeking is not supported on SectorAlignedReadStream.");
    }

    public static int AlignBufferSize(int sectorSizeBytes, int targetBytes = DefaultBufferSizeBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sectorSizeBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetBytes);

        long remainder = targetBytes % sectorSizeBytes;
        long aligned = remainder == 0
            ? targetBytes
            : checked((long)targetBytes + (sectorSizeBytes - remainder));

        if (aligned > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(sectorSizeBytes), sectorSizeBytes, "Sector size is too large.");
        }

        return (int)aligned;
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

        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (_bufferCount == 0)
        {
            int bytesRead = _inner.Read(_buffer, 0, _buffer.Length);
            if (bytesRead < 0 || bytesRead > _buffer.Length)
            {
                throw new IOException(
                    $"Underlying stream returned invalid byte count {bytesRead} (expected 0..{_buffer.Length}).");
            }

            if (bytesRead == 0)
            {
                return 0;
            }

            _bufferOffset = 0;
            _bufferCount = bytesRead;
        }

        int toCopy = Math.Min(buffer.Length, _bufferCount);
        _buffer.AsSpan(_bufferOffset, toCopy).CopyTo(buffer);
        _bufferOffset += toCopy;
        _bufferCount -= toCopy;
        _position += toCopy;
        return toCopy;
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

        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (_bufferCount == 0)
        {
            int bytesRead = await _inner.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (bytesRead < 0 || bytesRead > _buffer.Length)
            {
                throw new IOException(
                    $"Underlying stream returned invalid byte count {bytesRead} (expected 0..{_buffer.Length}).");
            }

            if (bytesRead == 0)
            {
                return 0;
            }

            _bufferOffset = 0;
            _bufferCount = bytesRead;
        }

        int toCopy = Math.Min(buffer.Length, _bufferCount);
        _buffer.AsMemory(_bufferOffset, toCopy).CopyTo(buffer);
        _bufferOffset += toCopy;
        _bufferCount -= toCopy;
        _position += toCopy;
        return toCopy;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        throw new NotSupportedException("Seeking is not supported on SectorAlignedReadStream.");
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException("Writing is not supported on SectorAlignedReadStream.");
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException("Writing is not supported on SectorAlignedReadStream.");
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        throw new NotSupportedException("Writing is not supported on SectorAlignedReadStream.");
    }

    public override Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        throw new NotSupportedException("Writing is not supported on SectorAlignedReadStream.");
    }

    public override ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("Writing is not supported on SectorAlignedReadStream.");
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
