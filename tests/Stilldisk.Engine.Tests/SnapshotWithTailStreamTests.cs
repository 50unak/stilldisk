using System.Security.Cryptography;

namespace Stilldisk.Engine.Tests;

public sealed class SnapshotWithTailStreamTests
{
    private const int SectorSize = 512;
    private const int TailSize = 4096;

    [Fact]
    public async Task ExactSnapshotLengthNeverOpensTailAndMatchesOracle()
    {
        byte[] oracle = CreatePatternBytes(16384, seed: 11);
        int tailOpenCount = 0;

        await using MemoryStream snapshot = new(oracle, writable: false);
        await using SnapshotWithTailStream combined = new(
            snapshot,
            oracle.Length,
            SectorSize,
            (_, _) =>
            {
                tailOpenCount++;
                throw new InvalidOperationException("Tail should not be opened when snapshot is complete.");
            });

        byte[] actual = await ReadAllAsync(combined, bufferSize: 1024);

        Assert.Equal(0, tailOpenCount);
        Assert.Equal(SHA256.HashData(oracle), SHA256.HashData(actual));
    }

    [Fact]
    public async Task ShortSnapshotAppendsExact4096ByteTailIncludingBackupBootSector()
    {
        byte[] oracle = CreatePatternBytes((4096 * 4) + TailSize, seed: 22);
        // Stamp a distinct 512-byte backup boot sector signature at the very end.
        byte[] backupBootSector = CreatePatternBytes(512, seed: 200);
        backupBootSector[510] = 0x55;
        backupBootSector[511] = 0xAA;
        Buffer.BlockCopy(backupBootSector, 0, oracle, oracle.Length - 512, 512);

        long snapshotLength = oracle.Length - TailSize;
        long? requestedOffset = null;
        long? requestedLength = null;

        await using MemoryStream snapshot = new(oracle[..(int)snapshotLength], writable: false);
        await using SnapshotWithTailStream combined = new(
            snapshot,
            oracle.Length,
            SectorSize,
            (offset, length) =>
            {
                requestedOffset = offset;
                requestedLength = length;
                return new MemoryStream(oracle[(int)offset..(int)(offset + length)], writable: false);
            });

        byte[] actual = await ReadAllAsync(combined, bufferSize: 3000);

        Assert.Equal(snapshotLength, requestedOffset);
        Assert.Equal(TailSize, requestedLength);
        Assert.Equal(oracle.Length, actual.Length);
        Assert.Equal(oracle, actual);
        Assert.Equal(0x55, actual[^2]);
        Assert.Equal(0xAA, actual[^1]);
    }

    [Fact]
    public void SyncReadAlsoSeamlesslyAppendsTail()
    {
        byte[] oracle = CreatePatternBytes(8192 + TailSize, seed: 33);
        int snapshotLength = oracle.Length - TailSize;
        int tailOpenCount = 0;

        using MemoryStream snapshot = new(oracle[..snapshotLength], writable: false);
        using SnapshotWithTailStream combined = new(
            snapshot,
            oracle.Length,
            SectorSize,
            (offset, length) =>
            {
                tailOpenCount++;
                return new MemoryStream(oracle[(int)offset..(int)(offset + length)], writable: false);
            });

        using MemoryStream output = new();
        byte[] buffer = new byte[1024];
        int read;
        while ((read = combined.Read(buffer, 0, buffer.Length)) > 0)
        {
            output.Write(buffer, 0, read);
        }

        Assert.Equal(1, tailOpenCount);
        Assert.Equal(oracle, output.ToArray());
    }

    [Fact]
    public async Task SnapshotLongerThanPartitionSizeThrowsInvalidDataException()
    {
        byte[] oversized = CreatePatternBytes(4096 + 1, seed: 44);
        int tailOpenCount = 0;

        await using MemoryStream snapshot = new(oversized, writable: false);
        await using SnapshotWithTailStream combined = new(
            snapshot,
            expectedPartitionSizeBytes: 4096,
            SectorSize,
            (_, _) =>
            {
                tailOpenCount++;
                return Stream.Null;
            });

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAllAsync(combined, bufferSize: 1024));
        Assert.Equal(0, tailOpenCount);
    }

    [Fact]
    public async Task UnalignedTailRemainderThrowsInvalidDataException()
    {
        byte[] partial = CreatePatternBytes(4096 - 100, seed: 55);
        int tailOpenCount = 0;

        await using MemoryStream snapshot = new(partial, writable: false);
        await using SnapshotWithTailStream combined = new(
            snapshot,
            expectedPartitionSizeBytes: 4096,
            SectorSize,
            (_, _) =>
            {
                tailOpenCount++;
                return Stream.Null;
            });

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAllAsync(combined, bufferSize: 4096));
        Assert.Equal(0, tailOpenCount);
    }

    [Fact]
    public async Task ShortOrOversizedTailThrowsInvalidDataException()
    {
        byte[] prefix = CreatePatternBytes(4096, seed: 66);

        await using (MemoryStream snapshot = new(prefix, writable: false))
        await using (SnapshotWithTailStream combined = new(
            snapshot,
            expectedPartitionSizeBytes: 8192,
            SectorSize,
            (_, _) => new MemoryStream(new byte[2048], writable: false)))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => ReadAllAsync(combined, bufferSize: 4096));
        }

        await using (MemoryStream snapshot = new(prefix, writable: false))
        await using (SnapshotWithTailStream combined = new(
            snapshot,
            expectedPartitionSizeBytes: 8192,
            SectorSize,
            (_, _) => new MemoryStream(new byte[4097], writable: false)))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => ReadAllAsync(combined, bufferSize: 4096));
        }
    }

    [Fact]
    public async Task TailStreamIoExceptionPropagatesAndDisposesBothStreams()
    {
        TrackingStream snapshot = new(CreatePatternBytes(4096, seed: 77));
        TrackingStream tail = new(new byte[TailSize], throwAtByte: 512, new IOException("Tail read failed."));

        await using (SnapshotWithTailStream combined = new(
            snapshot,
            expectedPartitionSizeBytes: 4096 + TailSize,
            SectorSize,
            (_, _) => tail))
        {
            IOException ex = await Assert.ThrowsAsync<IOException>(() => ReadAllAsync(combined, bufferSize: 1024));
            Assert.Contains("Tail read failed", ex.Message, StringComparison.Ordinal);
        }

        Assert.True(snapshot.Disposed);
        Assert.True(tail.Disposed);
    }

    [Fact]
    public async Task ZeroBytePartitionNeverOpensTail()
    {
        int tailOpenCount = 0;
        await using MemoryStream snapshot = new([], writable: false);
        await using SnapshotWithTailStream combined = new(
            snapshot,
            expectedPartitionSizeBytes: 0,
            SectorSize,
            (_, _) =>
            {
                tailOpenCount++;
                return Stream.Null;
            });

        byte[] actual = await ReadAllAsync(combined, bufferSize: 512);
        Assert.Empty(actual);
        Assert.Equal(0, tailOpenCount);
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream, int bufferSize)
    {
        using MemoryStream output = new();
        byte[] buffer = new byte[bufferSize];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static byte[] CreatePatternBytes(int length, byte seed)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 37 + seed) & 0xFF);
        }

        return data;
    }

    private sealed class TrackingStream(
        byte[] data,
        int? throwAtByte = null,
        Exception? exceptionToThrow = null) : Stream
    {
        private int _position;

        public bool Disposed { get; private set; }

        public override bool CanRead => !Disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (throwAtByte.HasValue && _position >= throwAtByte.Value)
            {
                throw exceptionToThrow!;
            }

            int remaining = data.Length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            int toCopy = Math.Min(count, remaining);
            if (throwAtByte.HasValue && _position + toCopy > throwAtByte.Value)
            {
                toCopy = Math.Max(1, throwAtByte.Value - _position);
            }

            Array.Copy(data, _position, buffer, offset, toCopy);
            _position += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            byte[] temp = new byte[buffer.Length];
            try
            {
                int read = Read(temp, 0, temp.Length);
                temp.AsMemory(0, read).CopyTo(buffer);
                return ValueTask.FromResult(read);
            }
            catch (Exception ex)
            {
                return ValueTask.FromException<int>(ex);
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            Disposed = true;
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
