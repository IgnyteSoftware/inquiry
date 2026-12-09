using System.Buffers;
using System.Runtime.InteropServices;

namespace Inquiry.Pipeline;

/// <summary>
/// Collects the rows of a buffered list read. Results of up to 16 rows, and results that fit a
/// capacity hint, use the <see cref="List{T}"/> directly. Larger results spill into chunked arrays
/// rented from <see cref="ArrayPool{T}.Shared"/> (capped at 4,096 elements per chunk so chunks stay
/// small and never recopy on growth) and are copied once into a list of the exact size (#506).
/// </summary>
/// <remarks>
/// Callers keep the state in one <see cref="object"/> local, which holds either the list or the
/// pooled state. Async read loops hoist that local, so one reference keeps the state machine the
/// same size as the <see cref="List{T}"/> local it replaces.
/// </remarks>
internal static class InquiryBufferedList<T>
    where T : class
{
    // Matches the third List<T> growth step and the shared pool's smallest bucket.
    internal const int PoolThreshold = 16;

    // Cap rented segment sizes so pooled arrays stay small (<= 32 KiB on 64-bit) and avoid Gen2
    // ArrayPool bucket trimming or large contiguous copies on growth.
    private const int InitialSegmentLength = 64;
    private const int MaxSegmentLength = 4096;

    public static object Start(int capacityHint)
        => capacityHint > 0 ? new List<T>(capacityHint) : new List<T>();

    public static PooledRows Promote(List<T> list, T firstOverflowItem)
        => new(list, firstOverflowItem);

    public static void Add(ref object? rows, T item)
    {
        if (rows is PooledRows pooled)
        {
            pooled.Append(item);
            return;
        }

        var list = (List<T>)rows!;
        if (list.Count == list.Capacity && list.Count >= PoolThreshold)
        {
            rows = new PooledRows(list, item);
            return;
        }

        list.Add(item);
    }

    public static List<T> Complete(object? rows)
        => rows is PooledRows pooled ? pooled.ToExactList() : (List<T>)rows!;

    /// <summary>Returns pooled storage after a failed read. Does nothing after <see cref="Complete"/>.</summary>
    public static void Release(object? rows)
    {
        if (rows is PooledRows pooled)
        {
            pooled.ReturnBuffers();
        }
    }

    internal sealed class PooledRows
    {
        private readonly List<T> _list;
        private List<T[]>? _fullSegments;
        private T[]? _current;
        private int _currentIndex;
        private int _fullCount;

        public PooledRows(List<T> list, T item)
        {
            _list = list;
            var segment = ArrayPool<T>.Shared.Rent(InitialSegmentLength);
            segment[0] = item;
            _current = segment;
            _currentIndex = 1;
        }

        public T[] CurrentSegment => _current!;

        public int CurrentIndex => _currentIndex;

        public void Append(T item)
        {
            var segment = _current!;
            var index = _currentIndex;
            if ((uint)index >= (uint)segment.Length)
            {
                segment = AdvanceSegment(index);
                index = 0;
            }

            segment[index] = item;
            _currentIndex = index + 1;
        }

        public T[] AdvanceSegment(int filledLength)
        {
            var previous = _current!;
            _fullSegments ??= new List<T[]>(4);
            _fullSegments.Add(previous);
            // Clear _current before renting so a failed Rent cannot double-return previous via both fields.
            _current = null;
            _currentIndex = 0;
            _fullCount += filledLength;

            var nextLength = previous.Length < MaxSegmentLength
                ? Math.Min(previous.Length * 2, MaxSegmentLength)
                : MaxSegmentLength;
            var next = ArrayPool<T>.Shared.Rent(nextLength);
            _current = next;
            return next;
        }

        public void CommitIndex(int index) => _currentIndex = index;

        public List<T> ToExactList()
        {
            var list = _list;
            var initialCount = list.Count;
            var totalCount = initialCount + _fullCount + _currentIndex;

            // Growing Capacity preserves the initial elements already at list[0..initialCount].
            list.Capacity = totalCount;
            CollectionsMarshal.SetCount(list, totalCount);
            var destination = CollectionsMarshal.AsSpan(list);
            var offset = initialCount;

            var fullSegments = _fullSegments;
            if (fullSegments is not null)
            {
                _fullSegments = null;
                for (var i = 0; i < fullSegments.Count; i++)
                {
                    var segment = fullSegments[i];
                    segment.AsSpan().CopyTo(destination.Slice(offset));
                    offset += segment.Length;
                    Return(segment, segment.Length);
                }
            }

            var current = _current;
            if (current is not null)
            {
                _current = null;
                var count = _currentIndex;
                current.AsSpan(0, count).CopyTo(destination.Slice(offset));
                Return(current, count);
            }

            return list;
        }

        public void ReturnBuffers()
        {
            var fullSegments = _fullSegments;
            if (fullSegments is not null)
            {
                _fullSegments = null;
                for (var i = 0; i < fullSegments.Count; i++)
                {
                    var segment = fullSegments[i];
                    Return(segment, segment.Length);
                }
            }

            var current = _current;
            if (current is not null)
            {
                _current = null;
                // A tight loop may throw before CommitIndex runs; clearing the whole (<=4096) segment
                // ensures no entity references remain reachable in the shared pool.
                Return(current, current.Length);
            }
        }

        // Clear the used slots so the pool does not keep entities reachable.
        private static void Return(T[] buffer, int count)
        {
            Array.Clear(buffer, 0, count);
            ArrayPool<T>.Shared.Return(buffer);
        }
    }
}
