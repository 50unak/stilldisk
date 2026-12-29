namespace Stilldisk.Engine.Tests;

public sealed class SectorAlignedReadStreamTests
{
    [Fact]
    public async Task EveryUnderlyingReadAsyncCountIsExactMultipleOfSectorSize()
    {
        const int sectorSize = 512;
        const int alignedBufferSize = 4096;
        byte[] payload = CreateBytes((1024 * 1024) + 777);

        using RecordingReadStream inner = new(payload);
        await using SectorAlignedReadStream aligned = new(inner, sectorSize, alignedBufferSize);

        List<byte> result = [];
        int[] requestSizes = [37, (1024 * 1024) + 13, 500, 128];
        foreach (int size in requestSizes)
        {
            byte[] buf = new byte[size];
            int totalRead = 0;
            while (totalRead < size)
            {
                int read = await aligned.ReadAsync(buf.AsMemory(totalRead, size - totalRead));
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            result.AddRange(buf.AsSpan(0, totalRead).ToArray());
        }

        byte[] rest = new byte[4096];
        while (true)
        {
            int read = await aligned.ReadAsync(rest);
            if (read == 0)
            {
                break;
            }

            result.AddRange(rest.AsSpan(0, read).ToArray());
        }

        Assert.Equal(payload, result.ToArray());
        Assert.NotEmpty(inner.RequestedReadCounts);
        Assert.All(inner.RequestedReadCounts, count =>
        {
            Assert.True(count > 0);
            Assert.Equal(0, count % sectorSize);
            Assert.Equal(alignedBufferSize, count);
        });
    }

    [Fact]
    public async Task ComposedWithBoundedReadStreamStopsAtLogicalLimitWithAlignedReads()
    {
        const int sectorSize = 4096;
        byte[] diskBytes = CreateBytes(sectorSize * 5);
        int logicalLimit = (sectorSize * 2) + 123;

        using RecordingReadStream inner = new(diskBytes);
        await using SectorAlignedReadStream aligned = new(inner, sectorSize, sectorSize * 2);
        await using BoundedReadStream bounded = new(aligned, logicalLimit);

        await using MemoryStream output = new();
        await bounded.CopyToAsync(output);

        Assert.Equal(diskBytes[..logicalLimit], output.ToArray());
        Assert.All(inner.RequestedReadCounts, count => Assert.Equal(0, count % sectorSize));
    }

    [Fact]
    public void RejectsInvalidSectorOrUnalignedBufferSize()
    {
        using MemoryStream inner = new();
        Assert.Throws<ArgumentOutOfRangeException>(() => new SectorAlignedReadStream(inner, sectorSizeBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SectorAlignedReadStream(inner, sectorSizeBytes: 512, bufferSizeBytes: 256));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SectorAlignedReadStream(inner, sectorSizeBytes: 512, bufferSizeBytes: 1000));
    }

    private static byte[] CreateBytes(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 17 + 3) & 0xFF);
        }

        return data;
    }

    private sealed class RecordingReadStream(byte[] data) : Stream
    {
        private int _offset;

        public List<int> RequestedReadCounts { get; } = [];

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            RequestedReadCounts.Add(count);
            int toCopy = Math.Min(count, data.Length - _offset);
            Array.Copy(data, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            RequestedReadCounts.Add(buffer.Length);
            int toCopy = Math.Min(buffer.Length, data.Length - _offset);
            data.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
            _offset += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
