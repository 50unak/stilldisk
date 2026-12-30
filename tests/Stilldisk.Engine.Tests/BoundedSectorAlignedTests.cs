namespace Stilldisk.Engine.Tests;

public sealed class BoundedSectorAlignedTests
{
    [Fact]
    public async Task WrapBoundedSectorAlignedNeverOverReadsPastRangeBoundaryAsync()
    {
        const int sectorSize = 512;
        const int tailLength = 4096;
        byte[] payload = CreatePattern(tailLength, seed: 11);
        StrictBoundaryStream inner = new(payload, sectorSize, tailLength);

        await using Stream wrapped = WindowsPartitionStreamOpener.WrapBoundedSectorAligned(
            inner,
            sectorSize,
            tailLength);

        byte[] readBack = await ReadAllAsync(wrapped);

        Assert.Equal(payload, readBack);
        Assert.Equal(tailLength, inner.TotalBytesRequested);
        Assert.Equal(1, inner.ReadCallCount);
    }

    [Fact]
    public void WrapBoundedSectorAlignedNeverOverReadsPastRangeBoundarySync()
    {
        const int sectorSize = 512;
        const int length = 1024 * 1024 + 4096;
        byte[] payload = CreatePattern(length, seed: 23);
        StrictBoundaryStream inner = new(payload, sectorSize, length);

        using Stream wrapped = WindowsPartitionStreamOpener.WrapBoundedSectorAligned(
            inner,
            sectorSize,
            length);

        using MemoryStream output = new();
        byte[] chunk = new byte[777];
        int n;
        while ((n = wrapped.Read(chunk, 0, chunk.Length)) > 0)
        {
            output.Write(chunk, 0, n);
        }

        Assert.Equal(payload, output.ToArray());
        Assert.Equal(length, inner.TotalBytesRequested);
        Assert.Equal(2, inner.ReadCallCount);
    }

    [Fact]
    public async Task WrapBoundedSectorAlignedZeroLengthNeverReadsInnerStreamAsync()
    {
        StrictBoundaryStream inner = new([], sectorSizeBytes: 512, maxAllowedEnd: 0);

        await using Stream wrapped = WindowsPartitionStreamOpener.WrapBoundedSectorAligned(
            inner,
            sectorSizeBytes: 512,
            maxBytes: 0);

        byte[] readBack = await ReadAllAsync(wrapped);

        Assert.Empty(readBack);
        Assert.Equal(0, inner.ReadCallCount);
        Assert.Equal(0, inner.TotalBytesRequested);
    }

    [Theory]
    [InlineData(512, 512)]
    [InlineData(512, 1024)]
    [InlineData(4096, 4096)]
    public async Task WrapBoundedSectorAlignedSubPageRangeNeverOverReadsAsync(int sectorSize, int length)
    {
        byte[] payload = CreatePattern(length, seed: 37);
        StrictBoundaryStream inner = new(payload, sectorSize, length);

        await using Stream wrapped = WindowsPartitionStreamOpener.WrapBoundedSectorAligned(
            inner,
            sectorSize,
            length);

        byte[] readBack = await ReadAllAsync(wrapped);

        Assert.Equal(payload, readBack);
        Assert.Equal(length, inner.TotalBytesRequested);
        Assert.Equal(1, inner.ReadCallCount);
    }

    [Fact]
    public async Task WrapBoundedSectorAlignedShortInnerReadStaysBoundedAndAlignedAsync()
    {
        const int sectorSize = 512;
        const int length = 4096;
        byte[] payload = CreatePattern(length, seed: 41);
        StrictBoundaryStream inner = new(payload, sectorSize, length, maxBytesPerRead: 2560);

        await using Stream wrapped = WindowsPartitionStreamOpener.WrapBoundedSectorAligned(
            inner,
            sectorSize,
            length);

        byte[] readBack = await ReadAllAsync(wrapped);

        Assert.Equal(payload, readBack);
        Assert.Equal(2, inner.ReadCallCount);
        Assert.Equal([4096, 1536], inner.RequestedLengths);
    }

    [Theory]
    [InlineData(512, 513)]
    [InlineData(4096, 512)]
    [InlineData(4096, 4097)]
    public void WrapBoundedSectorAlignedRejectsUnalignedBound(int sectorSize, long maxBytes)
    {
        using MemoryStream inner = new();
        Assert.Throws<ArgumentOutOfRangeException>(
            () => WindowsPartitionStreamOpener.WrapBoundedSectorAligned(inner, sectorSize, maxBytes));
    }

    [Fact]
    public void OpenSnapshotReadRejectsUnalignedPartitionSizeBeforeOpeningHandle()
    {
        WindowsPartitionStreamOpener opener = new();
        FakeSnapshotHandle snapshot = new(@"\\?\NONEXISTENT_STILLDISK_DEVICE_FOR_VALIDATION");
        Stilldisk.Disk.PartitionDescriptor unaligned = new()
        {
            Index = 1,
            Name = "Unaligned",
            StartOffsetBytes = 0,
            SizeBytes = 513,
            GptTypeId = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
            GptPartitionId = Guid.NewGuid().ToString("D"),
            FileSystem = "NTFS",
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => opener.OpenSnapshotRead(snapshot, unaligned, 512));
        Assert.Throws<ArgumentOutOfRangeException>(() => opener.OpenSnapshotRead(snapshot, unaligned with { SizeBytes = 512 }, 4096));
    }

    private sealed class FakeSnapshotHandle(string devicePath) : Stilldisk.Vss.IVssSnapshotHandle
    {
        public Guid SnapshotId { get; } = Guid.NewGuid();

        public string VolumePath => @"C:\";

        public string SnapshotDevicePath => devicePath;

        public DateTimeOffset CreatedUtc => DateTimeOffset.UtcNow;

        public Task CompleteBackupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task WrapBoundedSectorAlignedPropagatesDisposeAndDisposeAsync()
    {
        StrictBoundaryStream syncInner = new([], sectorSizeBytes: 512, maxAllowedEnd: 0);
        using (Stream wrapped = WindowsPartitionStreamOpener.WrapBoundedSectorAligned(syncInner, 512, 0))
        {
        }

        Assert.True(syncInner.IsDisposed);

        StrictBoundaryStream asyncInner = new([], sectorSizeBytes: 512, maxAllowedEnd: 0);
        await using (Stream wrapped = WindowsPartitionStreamOpener.WrapBoundedSectorAligned(asyncInner, 512, 0))
        {
        }

        Assert.True(asyncInner.IsDisposed);
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using MemoryStream output = new();
        byte[] buf = new byte[4096];
        int n;
        while ((n = await stream.ReadAsync(buf)) > 0)
        {
            output.Write(buf, 0, n);
        }

        return output.ToArray();
    }

    private static byte[] CreatePattern(int length, int seed)
    {
        byte[] data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>
    /// Simulates a raw disk handle that fails with CRC error if any read attempts to cross
    /// <paramref name="maxAllowedEnd"/> or requests an unaligned length.
    /// </summary>
    private sealed class StrictBoundaryStream(
        byte[] data,
        int sectorSizeBytes,
        long maxAllowedEnd,
        int? maxBytesPerRead = null) : Stream
    {
        private long _position;

        public long TotalBytesRequested { get; private set; }

        public int ReadCallCount { get; private set; }

        public List<int> RequestedLengths { get; } = [];

        public bool IsDisposed { get; private set; }

        public override bool CanRead => true;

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
            ValidateRead(count);
            return CopyNext(buffer.AsSpan(offset, count));
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ValidateRead(buffer.Length);
            return ValueTask.FromResult(CopyNext(buffer.Span));
        }

        private void ValidateRead(int requestedCount)
        {
            ReadCallCount++;
            RequestedLengths.Add(requestedCount);
            if (requestedCount % sectorSizeBytes != 0)
            {
                throw new IOException($"Unaligned read length {requestedCount} (sector {sectorSizeBytes}).");
            }

            if (_position + requestedCount > maxAllowedEnd)
            {
                throw new IOException(
                    $"Data error (cyclic redundancy check): over-read [{_position}, {_position + requestedCount}) beyond {maxAllowedEnd}.");
            }

            TotalBytesRequested += requestedCount;
        }

        private int CopyNext(Span<byte> destination)
        {
            int remaining = data.Length - (int)_position;
            if (remaining <= 0)
            {
                return 0;
            }

            int toCopy = Math.Min(remaining, destination.Length);
            if (maxBytesPerRead is int cap && toCopy > cap)
            {
                toCopy = cap;
            }

            data.AsSpan((int)_position, toCopy).CopyTo(destination);
            _position += toCopy;
            return toCopy;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                IsDisposed = true;
            }

            base.Dispose(disposing);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
