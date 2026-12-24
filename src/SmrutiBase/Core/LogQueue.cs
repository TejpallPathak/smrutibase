using System.Runtime.InteropServices;
using System.Text;

namespace SmrutiBase;

/// <summary>
/// The log entries that wait for the writer (<see cref="ActivityLog"/>), in the order they were added: each one's level,
/// time, message and data as UTF-8, one after another in blocks of memory outside the garbage collector. An entry of a
/// plain request takes about 250 bytes this way and no .NET object, where a string for each part took over 1 KB, and a
/// block goes back to the system as soon as its entries are written.
/// </summary>
internal sealed unsafe class LogQueue : IDisposable
{
    // over 1 MB, Windows and glibc take a block from the system and give it back when it is freed
    private const int BlockSize = 1 << 20;
    private const int Header = sizeof(long) + 3 * sizeof(int);

    /// <summary>A part of the queue. Only one thread uses it at a time: the adding threads under the lock, then the writer.</summary>
    internal sealed class Block(int size)
    {
        public byte* Data = (byte*)NativeMemory.Alloc((nuint)size);
        public readonly int Size = size;
        public int Length, Count;

        public void Free()
        {
            NativeMemory.Free(Data);
            Data = null;
        }
    }

    /// <summary>An entry of a block; its texts are only there until the block is freed.</summary>
    internal readonly ref struct Entry(long created, int level, ReadOnlySpan<byte> message, ReadOnlySpan<byte> data)
    {
        /// <summary>UTC, in DateTime ticks.</summary>
        public readonly long Created = created;
        public readonly int Level = level;
        public readonly ReadOnlySpan<byte> Message = message, Data = data;
    }

    private readonly Lock _gate = new();
    private readonly Queue<Block> _full = new();
    private Block? _last;
    private int _count;
    private long _bytes;
    private bool _disposed;

    /// <summary>The entries that no one has taken yet.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>What the entries take, those the writer has taken but not freed included.</summary>
    public long Bytes => Volatile.Read(ref _bytes);

    /// <summary>
    /// Adds an entry; returns how many there are now and what they take. Its time (in UTC ticks) is now, or
    /// <paramref name="created"/>, where 0 stands for none.
    /// </summary>
    public (int Count, long Bytes) Add(int level, ReadOnlySpan<byte> message, ReadOnlySpan<byte> data, long created = -1)
    {
        var size = Header + message.Length + data.Length;
        if (created < 0) created = DateTime.UtcNow.Ticks;
        lock (_gate)
        {
            if (_disposed) return (0, 0);
            if (_last is null || _last.Size - _last.Length < size)
            {
                if (_last is not null) _full.Enqueue(_last);
                _last = new Block(Math.Max(BlockSize, size));
            }
            var to = _last.Data + _last.Length;
            MemoryMarshal.Write(new Span<byte>(to, sizeof(long)), created);
            MemoryMarshal.Write(new Span<byte>(to + 8, sizeof(int)), level);
            MemoryMarshal.Write(new Span<byte>(to + 12, sizeof(int)), message.Length);
            MemoryMarshal.Write(new Span<byte>(to + 16, sizeof(int)), data.Length);
            message.CopyTo(new Span<byte>(to + Header, message.Length));
            data.CopyTo(new Span<byte>(to + Header + message.Length, data.Length));
            _last.Length += size;
            _last.Count++;
            _bytes += size;
            return (++_count, _bytes);
        }
    }

    /// <summary>Takes the oldest block, which the caller frees with <see cref="Free"/>; null when nothing waits.</summary>
    public Block? Take()
    {
        lock (_gate)
        {
            if (!_full.TryDequeue(out var block)) (block, _last) = (_last, null);
            if (block is not null) _count -= block.Count;
            return block;
        }
    }

    /// <summary>The entries of a block are written (or given up): its memory is free again.</summary>
    public void Free(Block block)
    {
        lock (_gate) _bytes -= block.Length;
        block.Free();
    }

    /// <summary>The entry at <paramref name="at"/>, which moves to the next one; false at the block's end.</summary>
    public static bool Next(Block block, ref int at, out Entry entry)
    {
        entry = default;
        if (at >= block.Length) return false;
        var from = block.Data + at;
        var (message, data) = (MemoryMarshal.Read<int>(new ReadOnlySpan<byte>(from + 12, sizeof(int))), MemoryMarshal.Read<int>(new ReadOnlySpan<byte>(from + 16, sizeof(int))));
        entry = new Entry(MemoryMarshal.Read<long>(new ReadOnlySpan<byte>(from, sizeof(long))), MemoryMarshal.Read<int>(new ReadOnlySpan<byte>(from + 8, sizeof(int))),
            new ReadOnlySpan<byte>(from + Header, message), new ReadOnlySpan<byte>(from + Header + message, data));
        at += Header + message + data;
        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            while (_full.TryDequeue(out var block)) block.Free();
            _last?.Free();
            _last = null;
        }
    }
}
