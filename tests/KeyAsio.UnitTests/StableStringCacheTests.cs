using System.Buffers.Binary;
using System.Text;
using KeyAsio.Core.Memory;
using KeyAsio.Core.Memory.Utils;

namespace KeyAsio.UnitTests;

public sealed class StableStringCacheTests
{
    [Theory]
    [InlineData("old-set", "map-set")]
    [InlineData("", "map-set")]
    [InlineData("旧目录", "新目录")]
    [InlineData("previous.osu", "new.osu")]
    public void ReusedAddress_RefreshesContents(string previous, string current)
    {
        var memory = new StringMemory();
        var reader = new CachedStringReader();
        memory.Write(previous);
        Assert.Equal(previous, reader.Get(memory, StringMemory.Reference));
        memory.Write(current);
        Assert.Equal(current, reader.Get(memory, StringMemory.Reference));
    }

    [Fact]
    public void StableContents_ReusesStringAndRecoversAfterReadFailure()
    {
        var memory = new StringMemory();
        var reader = new CachedStringReader();
        memory.Write(new string('a', 128));
        var original = reader.Get(memory, StringMemory.Reference);
        Assert.Equal(128, original.Length);
        Assert.Same(original, reader.Get(memory, StringMemory.Reference));

        memory.Unavailable = true;
        Assert.False(reader.TryGet(memory, StringMemory.Reference, out _));
        memory.Unavailable = false;
        memory.Write("current");
        Assert.Equal("current", reader.Get(memory, StringMemory.Reference));
    }

    private sealed class StringMemory : IMemoryReader
    {
        public const int Reference = 4;
        private const int Address = 16;
        private readonly byte[] _buffer = new byte[512];

        public bool Unavailable { get; set; }

        public void Write(string text)
        {
            BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(Reference), Address);
            BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(Address + 4), text.Length);
            Encoding.Unicode.GetBytes(text.AsSpan(), _buffer.AsSpan(Address + 8));
        }

        public bool ReadMemory(IntPtr address, Span<byte> buffer, int size, out int bytesRead)
        {
            bytesRead = 0;
            if (Unavailable && address != Reference) return false;
            _buffer.AsSpan((int)address, size).CopyTo(buffer);
            bytesRead = size;
            return true;
        }
    }
}
