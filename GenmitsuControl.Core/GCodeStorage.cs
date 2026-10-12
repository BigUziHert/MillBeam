using System.Collections;

namespace GenmitsuControl.Core;

/// <summary>A validated command and its source line. Canonical source slices avoid duplicating large input files.</summary>
public readonly struct GCodeLine : IEquatable<GCodeLine>
{
    private readonly string? _text;
    private readonly int _start;
    private readonly int _length;
    public int SourceLine { get; }
    public string Command => _text is null ? "" : _start == 0 && _length == _text.Length ? _text : _text.Substring(_start, _length);
    private ReadOnlySpan<char> CommandSpan => _text.AsSpan(_start, _length);

    public GCodeLine(int sourceLine, string command) : this(sourceLine, command, 0, command?.Length ?? 0) { }
    internal GCodeLine(int sourceLine, string text, int start, int length)
    {
        ArgumentNullException.ThrowIfNull(text);
        SourceLine = sourceLine;
        _text = text;
        _start = start;
        _length = length;
    }

    public bool Equals(GCodeLine other) => SourceLine == other.SourceLine && CommandSpan.SequenceEqual(other.CommandSpan);
    public override bool Equals(object? obj) => obj is GCodeLine other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(SourceLine, string.GetHashCode(CommandSpan, StringComparison.Ordinal));
    public static bool operator ==(GCodeLine left, GCodeLine right) => left.Equals(right);
    public static bool operator !=(GCodeLine left, GCodeLine right) => !left.Equals(right);
    public void Deconstruct(out int sourceLine, out string command) { sourceLine = SourceLine; command = Command; }
    public override string ToString() => $"GCodeLine {{ SourceLine = {SourceLine}, Command = {Command} }}";
}

/// <summary>
/// Append-only during parsing, read-only through every public collection interface. Fixed-size chunks avoid
/// copying multi-million-entry arrays or temporarily doubling their memory when capacity grows.
/// </summary>
internal sealed class GCodeStorage<T> : IReadOnlyList<T>, IList<T>
{
    private const int ChunkBits = 12;
    private const int ChunkSize = 1 << ChunkBits;
    private readonly List<T[]> _chunks = [];
    public int Count { get; private set; }
    public bool IsReadOnly => true;
    public T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            return _chunks[index >> ChunkBits][index & (ChunkSize - 1)];
        }
        set => throw new NotSupportedException("Validated G-code is read-only.");
    }

    internal void Append(T item)
    {
        int withinChunk = Count & (ChunkSize - 1);
        if (withinChunk == 0) _chunks.Add(new T[ChunkSize]);
        _chunks[^1][withinChunk] = item;
        Count++;
    }

    public IEnumerator<T> GetEnumerator()
    {
        int remaining = Count;
        foreach (var chunk in _chunks)
        {
            int count = Math.Min(remaining, ChunkSize);
            for (int index = 0; index < count; index++) yield return chunk[index];
            remaining -= count;
        }
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public int IndexOf(T item)
    {
        var comparer = EqualityComparer<T>.Default;
        int index = 0;
        foreach (var candidate in this)
        {
            if (comparer.Equals(candidate, item)) return index;
            index++;
        }
        return -1;
    }
    public bool Contains(T item) => IndexOf(item) >= 0;
    public void CopyTo(T[] array, int arrayIndex)
    {
        ArgumentNullException.ThrowIfNull(array);
        if (arrayIndex < 0 || arrayIndex > array.Length || Count > array.Length - arrayIndex)
            throw new ArgumentOutOfRangeException(nameof(arrayIndex));
        foreach (var item in this) array[arrayIndex++] = item;
    }
    public void Add(T item) => throw new NotSupportedException("Validated G-code is read-only.");
    public void Clear() => throw new NotSupportedException("Validated G-code is read-only.");
    public void Insert(int index, T item) => throw new NotSupportedException("Validated G-code is read-only.");
    public bool Remove(T item) => throw new NotSupportedException("Validated G-code is read-only.");
    public void RemoveAt(int index) => throw new NotSupportedException("Validated G-code is read-only.");
}
