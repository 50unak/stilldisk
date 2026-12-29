using System.Text;

namespace Stilldisk.Engine.Tests;

public sealed class BoundedReadStreamTests
{
    [Fact]
    public void ReadNeverExceedsLimit()
    {
        byte[] data = Encoding.ASCII.GetBytes("0123456789ABCDEF");
        using MemoryStream inner = new(data);
        using BoundedReadStream bounded = new(inner, maxBytes: 10);

        byte[] buffer = new byte[32];
        int first = bounded.Read(buffer, 0, buffer.Length);
        int second = bounded.Read(buffer, 0, buffer.Length);

        Assert.Equal(10, first);
        Assert.Equal(0, second);
        Assert.Equal("0123456789", Encoding.ASCII.GetString(buffer, 0, first));
        Assert.Equal(10, bounded.Position);
        Assert.Equal(10, bounded.Length);
        Assert.Equal(10, inner.Position);
    }

    [Fact]
    public async Task ReadAsyncNeverExceedsLimitAndHandlesShortReads()
    {
        byte[] data = Encoding.ASCII.GetBytes("ABCDEFGHIJKLMN");
        using ShortReadStream inner = new(data, maxChunkSize: 3);
        await using BoundedReadStream bounded = new(inner, maxBytes: 8);

        await using MemoryStream output = new();
        await bounded.CopyToAsync(output);

        Assert.Equal("ABCDEFGH", Encoding.ASCII.GetString(output.ToArray()));
        Assert.Equal(8, bounded.Position);
        Assert.Equal(8, inner.BytesRead);
    }

    [Fact]
    public void ZeroLimitReturnsZeroWithoutReadingInner()
    {
        using ShortReadStream inner = new([1, 2, 3, 4], maxChunkSize: 4);
        using BoundedReadStream bounded = new(inner, maxBytes: 0);

        byte[] buffer = new byte[4];
        Assert.Equal(0, bounded.Read(buffer, 0, buffer.Length));
        Assert.Equal(0, inner.BytesRead);
    }

    [Fact]
    public void ConstructorRejectsNegativeLimit()
    {
        using MemoryStream inner = new();
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedReadStream(inner, maxBytes: -1));
    }

    [Fact]
    public async Task RejectsWriteAndSeekOperations()
    {
        using MemoryStream inner = new([1, 2, 3]);
        await using BoundedReadStream bounded = new(inner, maxBytes: 3);

        Assert.False(bounded.CanWrite);
        Assert.False(bounded.CanSeek);
        Assert.True(bounded.CanRead);

        Assert.Throws<NotSupportedException>(() => bounded.Write([1], 0, 1));
        Assert.Throws<NotSupportedException>(() => bounded.Write([1]));
        await Assert.ThrowsAsync<NotSupportedException>(() => bounded.WriteAsync([1], 0, 1));
        await Assert.ThrowsAsync<NotSupportedException>(() => bounded.WriteAsync(new byte[] { 1 }.AsMemory()).AsTask());
        Assert.Throws<NotSupportedException>(() => bounded.SetLength(10));
        Assert.Throws<NotSupportedException>(() => bounded.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => bounded.Position = 1);
    }

    [Fact]
    public void RejectsNegativeByteCountFromInnerStream()
    {
        using InvalidCountStream inner = new(returnCount: -1);
        using BoundedReadStream bounded = new(inner, maxBytes: 8);

        Assert.Throws<IOException>(() => bounded.Read(new byte[4], 0, 4));
    }

    private sealed class ShortReadStream(byte[] data, int maxChunkSize) : Stream
    {
        private int _offset;

        public int BytesRead => _offset;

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
            int toCopy = Math.Min(Math.Min(count, maxChunkSize), data.Length - _offset);
            Array.Copy(data, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            int toCopy = Math.Min(Math.Min(buffer.Length, maxChunkSize), data.Length - _offset);
            data.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
            _offset += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class InvalidCountStream(int returnCount) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => returnCount;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
