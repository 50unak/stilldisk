namespace Stilldisk.Engine;

/// <summary>
/// Reads a VSS snapshot stream to EOF and, if the volume snapshot is shorter than the GPT
/// partition extent (for example due to the trailing NTFS backup boot sector cluster),
/// seamlessly appends the exact remaining bytes from a sector-aligned raw range opener.
/// </summary>
internal sealed class SnapshotWithTailStream : Stream
{
    public const long MaxRawTailBytes = 1024 * 1024;

    private readonly Stream _snapshotStream;
    private readonly long _expectedPartitionSizeBytes;
    private readonly int _sectorSizeBytes;
    private readonly Func<long, long, Stream> _openTailRange;
    private readonly bool _allowRawTail;
    private readonly string? _rawTailDisabledReason;

    private Stream? _tailStream;
    private long _snapshotBytes;
    private long _tailBytes;
    private bool _snapshotCompleted;
    private bool _completed;
    private bool _disposed;

    public SnapshotWithTailStream(
        Stream snapshotStream,
        long expectedPartitionSizeBytes,
        int sectorSizeBytes,
        Func<long, long, Stream> openTailRange,
        bool allowRawTail = true,
        string? rawTailDisabledReason = null)
    {
        ArgumentNullException.ThrowIfNull(snapshotStream);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedPartitionSizeBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sectorSizeBytes);
        ArgumentNullException.ThrowIfNull(openTailRange);

        _snapshotStream = snapshotStream;
        _expectedPartitionSizeBytes = expectedPartitionSizeBytes;
        _sectorSizeBytes = sectorSizeBytes;
        _openTailRange = openTailRange;
        _allowRawTail = allowRawTail;
        _rawTailDisabledReason = rawTailDisabledReason;
    }

    public override bool CanRead => !_disposed && _snapshotStream.CanRead && (_tailStream?.CanRead ?? true);

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => _expectedPartitionSizeBytes;

    public override long Position
    {
        get => checked(_snapshotBytes + _tailBytes);
        set => throw new NotSupportedException("Seeking is not supported on SnapshotWithTailStream.");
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

        if (_completed || buffer.IsEmpty)
        {
            return 0;
        }

        if (!_snapshotCompleted)
        {
            int bytesRead = _snapshotStream.Read(buffer);
            ValidateReadCount(bytesRead, buffer.Length, "snapshot");

            if (bytesRead > 0)
            {
                _snapshotBytes = checked(_snapshotBytes + bytesRead);
                EnsureWithinExpectedSize(_snapshotBytes, "Snapshot");
                return bytesRead;
            }

            if (!BeginTailIfNeeded())
            {
                return 0;
            }
        }

        int tailRead = _tailStream!.Read(buffer);
        ValidateReadCount(tailRead, buffer.Length, "tail");
        return ProcessTailRead(tailRead);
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

        if (_completed || buffer.IsEmpty)
        {
            return 0;
        }

        if (!_snapshotCompleted)
        {
            int bytesRead = await _snapshotStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            ValidateReadCount(bytesRead, buffer.Length, "snapshot");

            if (bytesRead > 0)
            {
                _snapshotBytes = checked(_snapshotBytes + bytesRead);
                EnsureWithinExpectedSize(_snapshotBytes, "Snapshot");
                return bytesRead;
            }

            if (!BeginTailIfNeeded())
            {
                return 0;
            }
        }

        int tailRead = await _tailStream!.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        ValidateReadCount(tailRead, buffer.Length, "tail");
        return ProcessTailRead(tailRead);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        throw new NotSupportedException("Seeking is not supported on SnapshotWithTailStream.");
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException("Writing is not supported on SnapshotWithTailStream.");
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException("Writing is not supported on SnapshotWithTailStream.");
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        throw new NotSupportedException("Writing is not supported on SnapshotWithTailStream.");
    }

    public override Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        throw new NotSupportedException("Writing is not supported on SnapshotWithTailStream.");
    }

    public override ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("Writing is not supported on SnapshotWithTailStream.");
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing)
            {
                List<Exception>? errors = null;
                try
                {
                    _tailStream?.Dispose();
                }
                catch (Exception ex)
                {
                    errors ??= [];
                    errors.Add(ex);
                }

                try
                {
                    _snapshotStream.Dispose();
                }
                catch (Exception ex)
                {
                    errors ??= [];
                    errors.Add(ex);
                }

                if (errors is { Count: 1 })
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
                }

                if (errors is { Count: > 1 })
                {
                    throw new AggregateException("Failed to dispose snapshot and tail streams.", errors);
                }
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            List<Exception>? errors = null;
            if (_tailStream is not null)
            {
                try
                {
                    await _tailStream.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    errors ??= [];
                    errors.Add(ex);
                }
            }

            try
            {
                await _snapshotStream.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors ??= [];
                errors.Add(ex);
            }

            await base.DisposeAsync().ConfigureAwait(false);

            if (errors is { Count: 1 })
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            if (errors is { Count: > 1 })
            {
                throw new AggregateException("Failed to dispose snapshot and tail streams.", errors);
            }

            return;
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }

    private bool BeginTailIfNeeded()
    {
        EnsureWithinExpectedSize(_snapshotBytes, "Snapshot");

        if (_snapshotBytes == _expectedPartitionSizeBytes)
        {
            _snapshotCompleted = true;
            _completed = true;
            return false;
        }

        if (_snapshotBytes == 0 && _expectedPartitionSizeBytes > 0)
        {
            throw new InvalidDataException(
                $"VSS snapshot returned 0 bytes for non-empty partition (expected {_expectedPartitionSizeBytes} bytes); " +
                "refusing full raw fallback.");
        }

        if (!_allowRawTail)
        {
            string reason = string.IsNullOrWhiteSpace(_rawTailDisabledReason)
                ? "raw tail splicing is disabled for this partition"
                : _rawTailDisabledReason;
            throw new InvalidDataException(
                $"Snapshot ended short of partition size ({_snapshotBytes}/{_expectedPartitionSizeBytes} bytes) " +
                $"and {reason}.");
        }

        long remaining = _expectedPartitionSizeBytes - _snapshotBytes;
        if (remaining > MaxRawTailBytes)
        {
            throw new InvalidDataException(
                $"Snapshot ended too far short of partition size ({_snapshotBytes}/{_expectedPartitionSizeBytes} bytes; " +
                $"missing tail {remaining} bytes exceeds maximum allowed {MaxRawTailBytes} bytes).");
        }

        if (remaining % _sectorSizeBytes != 0)
        {
            throw new InvalidDataException(
                $"Snapshot ended short of partition size ({_snapshotBytes}/{_expectedPartitionSizeBytes} bytes) " +
                $"and remaining tail ({remaining} bytes) is not aligned to sector size ({_sectorSizeBytes} bytes).");
        }

        Stream tailStream = _openTailRange(_snapshotBytes, remaining)
            ?? throw new InvalidDataException("Tail partition stream opener returned null.");
        _tailStream = tailStream;
        _snapshotCompleted = true;
        return true;
    }

    private int ProcessTailRead(int tailRead)
    {
        if (tailRead > 0)
        {
            _tailBytes = checked(_tailBytes + tailRead);
            long total = checked(_snapshotBytes + _tailBytes);
            EnsureWithinExpectedSize(total, "Snapshot+tail");
            return tailRead;
        }

        long finalTotal = checked(_snapshotBytes + _tailBytes);
        if (finalTotal != _expectedPartitionSizeBytes)
        {
            throw new InvalidDataException(
                $"Snapshot+tail ended with {finalTotal} bytes; expected exactly {_expectedPartitionSizeBytes} bytes.");
        }

        _completed = true;
        return 0;
    }

    private void EnsureWithinExpectedSize(long actualBytes, string label)
    {
        if (actualBytes > _expectedPartitionSizeBytes)
        {
            throw new InvalidDataException(
                $"{label} stream exceeded declared partition size ({actualBytes} > {_expectedPartitionSizeBytes} bytes).");
        }
    }

    private static void ValidateReadCount(int bytesRead, int maxCount, string label)
    {
        if (bytesRead < 0 || bytesRead > maxCount)
        {
            throw new IOException(
                $"Underlying {label} stream returned invalid byte count {bytesRead} (expected 0..{maxCount}).");
        }
    }
}
