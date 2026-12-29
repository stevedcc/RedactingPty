using System.Buffers;
using System.Security.Cryptography;
using System.Runtime.InteropServices;

namespace RedactingPty;

/// <summary>
/// A reusable, growable buffer whose used part is zeroed whenever text leaves it (<see cref="Clear"/>,
/// <see cref="RemoveStart"/>, <see cref="Truncate"/>) and before a larger array replaces it: what it held
/// is never left behind for the garbage collector. What is written to <see cref="GetSpan"/> or <see cref="GetMemory"/>
/// counts as used only after <see cref="Advance"/>: write no more than you advance by. Not thread-safe.
/// </summary>
internal sealed class ZeroedBuffer<T> : IBufferWriter<T> where T : unmanaged
{
    private const int MinimumCapacity = 256;

    private T[] _items = [];

    /// <summary>The number of elements in use.</summary>
    public int Length { get; private set; }

    /// <summary>The used part.</summary>
    public ReadOnlySpan<T> Written => _items.AsSpan(0, Length);

    /// <summary>The whole array, unused part included (the tests' view of what was left behind).</summary>
    internal ReadOnlySpan<T> Everything => _items;

    /// <summary>The array in use now (the tests keep it to see that growing zeroed it).</summary>
    internal T[] Items => _items;

    /// <summary>Makes room for <paramref name="more"/> elements after the used part.</summary>
    public void Reserve(int more)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(more);
        var needed = checked(Length + more);
        if (needed <= _items.Length)
            return;
        var doubled = (int)Math.Min(2L * _items.Length, Array.MaxLength);
        var larger = new T[Math.Max(needed, Math.Max(doubled, MinimumCapacity))];
        Written.CopyTo(larger);
        Zero(_items);
        _items = larger;
    }

    public void Append(ReadOnlySpan<T> items)
    {
        Reserve(items.Length);
        items.CopyTo(_items.AsSpan(Length));
        Length += items.Length;
    }

    /// <summary>Drops the first <paramref name="count"/> elements: the rest moves to the front.</summary>
    public void RemoveStart(int count)
    {
        var kept = Length - count;
        _items.AsSpan(count, kept).CopyTo(_items);
        Truncate(kept);
    }

    /// <summary>Drops everything from <paramref name="length"/> on.</summary>
    public void Truncate(int length)
    {
        Zero(_items.AsSpan(length, Length - length));
        Length = length;
    }

    public void Clear() => Truncate(0);

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _items.Length - Length);
        Length += count;
    }

    public Memory<T> GetMemory(int sizeHint = 0)
    {
        Reserve(Math.Max(sizeHint, 1));
        return _items.AsMemory(Length);
    }

    public Span<T> GetSpan(int sizeHint = 0)
    {
        Reserve(Math.Max(sizeHint, 1));
        return _items.AsSpan(Length);
    }

    private static void Zero(Span<T> items) => CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(items));
}
