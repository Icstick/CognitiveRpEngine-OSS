using System.Numerics;

namespace CognitiveRp.Kernel.Primitives;

/// <summary>
/// Self-contained C# 14 compressed uint32 copy-on-write bitmap grouped by high-16-bit container keys.
/// Array containers hold &lt;= 4096 sorted ushort elements; bitset containers hold &gt; 4096 elements in ulong[1024].
/// </summary>
public sealed class ImmutableRowBitmap
{
    public const int ArrayMaxCardinality = 4096;
    private const int BitsetWordCount = 1024; // 1024 * 64 = 65536 bits

    public static readonly ImmutableRowBitmap Empty = new([], [], 0);

    private readonly ushort[] _keys;
    private readonly IContainer[] _containers;
    private readonly int _count;

    private ImmutableRowBitmap(ushort[] keys, IContainer[] containers, int count)
    {
        _keys = keys;
        _containers = containers;
        _count = count;
    }

    public int Count => _count;
    public bool IsEmpty => _count == 0;

    public static ImmutableRowBitmap FromRange(IEnumerable<uint> values) => FromBulk(values);

    /// <summary>
    /// Bulk O(N) bitmap construction grouping by high-16-bit container keys,
    /// allocating at most one container per 65,536-ID bucket instead of cloning on every element.
    /// </summary>
    public static ImmutableRowBitmap FromBulk(IEnumerable<uint> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var buckets = new SortedDictionary<ushort, List<ushort>>();
        foreach (uint v in values)
        {
            ushort hi = (ushort)(v >> 16);
            ushort lo = (ushort)(v & 0xFFFF);
            if (!buckets.TryGetValue(hi, out List<ushort>? list))
            {
                list = [];
                buckets[hi] = list;
            }
            list.Add(lo);
        }

        if (buckets.Count == 0)
        {
            return Empty;
        }

        var keys = new ushort[buckets.Count];
        var containers = new IContainer[buckets.Count];
        int idx = 0;
        int totalCount = 0;

        foreach (var (hi, rawList) in buckets)
        {
            rawList.Sort();
            // Deduplicate in-place
            int write = 0;
            for (int i = 0; i < rawList.Count; i++)
            {
                if (write == 0 || rawList[i] != rawList[write - 1])
                {
                    rawList[write++] = rawList[i];
                }
            }
            if (write < rawList.Count)
            {
                rawList.RemoveRange(write, rawList.Count - write);
            }

            keys[idx] = hi;
            containers[idx] = rawList.Count <= ArrayMaxCardinality
                ? new ArrayContainer(rawList.ToArray())
                : BitsetContainer.FromSorted(rawList);
            totalCount += rawList.Count;
            idx++;
        }

        return new ImmutableRowBitmap(keys, containers, totalCount);
    }

    public bool Contains(uint id)
    {
        if (_keys.Length == 0)
        {
            return false;
        }

        ushort hi = (ushort)(id >> 16);
        int idx = Array.BinarySearch(_keys, hi);
        return idx >= 0 && _containers[idx].Contains((ushort)(id & 0xFFFF));
    }

    public ImmutableRowBitmap WithAdded(uint id)
    {
        ushort hi = (ushort)(id >> 16);
        ushort lo = (ushort)(id & 0xFFFF);
        int idx = Array.BinarySearch(_keys, hi);

        if (idx >= 0)
        {
            IContainer existing = _containers[idx];
            IContainer? updated = existing.WithAdded(lo);
            if (ReferenceEquals(updated, existing))
            {
                return this;
            }

            var newContainers = (IContainer[])_containers.Clone();
            newContainers[idx] = updated;
            return new ImmutableRowBitmap(_keys, newContainers, _count + 1);
        }

        int insertAt = ~idx;
        var newKeys = new ushort[_keys.Length + 1];
        var containers = new IContainer[_containers.Length + 1];
        Array.Copy(_keys, 0, newKeys, 0, insertAt);
        Array.Copy(_containers, 0, containers, 0, insertAt);
        newKeys[insertAt] = hi;
        containers[insertAt] = new ArrayContainer([lo]);
        Array.Copy(_keys, insertAt, newKeys, insertAt + 1, _keys.Length - insertAt);
        Array.Copy(_containers, insertAt, containers, insertAt + 1, _containers.Length - insertAt);
        return new ImmutableRowBitmap(newKeys, containers, _count + 1);
    }

    public ImmutableRowBitmap WithRemoved(uint id)
    {
        if (_keys.Length == 0)
        {
            return this;
        }

        ushort hi = (ushort)(id >> 16);
        ushort lo = (ushort)(id & 0xFFFF);
        int idx = Array.BinarySearch(_keys, hi);
        if (idx < 0)
        {
            return this;
        }

        IContainer existing = _containers[idx];
        IContainer? updated = existing.WithRemoved(lo);
        if (ReferenceEquals(updated, existing))
        {
            return this;
        }

        if (updated is null)
        {
            if (_keys.Length == 1)
            {
                return Empty;
            }

            var newKeys = new ushort[_keys.Length - 1];
            var newContainers = new IContainer[_containers.Length - 1];
            Array.Copy(_keys, 0, newKeys, 0, idx);
            Array.Copy(_containers, 0, newContainers, 0, idx);
            Array.Copy(_keys, idx + 1, newKeys, idx, _keys.Length - idx - 1);
            Array.Copy(_containers, idx + 1, newContainers, idx, _containers.Length - idx - 1);
            return new ImmutableRowBitmap(newKeys, newContainers, _count - 1);
        }

        var replaced = (IContainer[])_containers.Clone();
        replaced[idx] = updated;
        return new ImmutableRowBitmap(_keys, replaced, _count - 1);
    }

    public ImmutableRowBitmap Intersect(ImmutableRowBitmap other)
    {
        if (_count == 0 || other._count == 0)
        {
            return Empty;
        }

        var keys = new List<ushort>(Math.Min(_keys.Length, other._keys.Length));
        var containers = new List<IContainer>(Math.Min(_keys.Length, other._keys.Length));
        int totalCount = 0;

        int i = 0;
        int j = 0;
        while (i < _keys.Length && j < other._keys.Length)
        {
            ushort ki = _keys[i];
            ushort kj = other._keys[j];
            if (ki == kj)
            {
                IContainer? intersected = IntersectContainers(_containers[i], other._containers[j]);
                if (intersected is not null && intersected.Cardinality > 0)
                {
                    keys.Add(ki);
                    containers.Add(intersected);
                    totalCount += intersected.Cardinality;
                }
                i++;
                j++;
            }
            else if (ki < kj)
            {
                i++;
            }
            else
            {
                j++;
            }
        }

        return totalCount == 0 ? Empty : new ImmutableRowBitmap([.. keys], [.. containers], totalCount);
    }

    public ImmutableRowBitmap Union(ImmutableRowBitmap other)
    {
        if (_count == 0) return other;
        if (other._count == 0) return this;

        var keys = new List<ushort>(_keys.Length + other._keys.Length);
        var containers = new List<IContainer>(_keys.Length + other._keys.Length);
        int totalCount = 0;

        int i = 0;
        int j = 0;
        while (i < _keys.Length && j < other._keys.Length)
        {
            ushort ki = _keys[i];
            ushort kj = other._keys[j];
            if (ki == kj)
            {
                IContainer merged = UnionContainers(_containers[i], other._containers[j]);
                keys.Add(ki);
                containers.Add(merged);
                totalCount += merged.Cardinality;
                i++;
                j++;
            }
            else if (ki < kj)
            {
                keys.Add(ki);
                containers.Add(_containers[i]);
                totalCount += _containers[i].Cardinality;
                i++;
            }
            else
            {
                keys.Add(kj);
                containers.Add(other._containers[j]);
                totalCount += other._containers[j].Cardinality;
                j++;
            }
        }

        while (i < _keys.Length)
        {
            keys.Add(_keys[i]);
            containers.Add(_containers[i]);
            totalCount += _containers[i].Cardinality;
            i++;
        }

        while (j < other._keys.Length)
        {
            keys.Add(other._keys[j]);
            containers.Add(other._containers[j]);
            totalCount += other._containers[j].Cardinality;
            j++;
        }

        return new ImmutableRowBitmap([.. keys], [.. containers], totalCount);
    }

    public uint[] ToArray()
    {
        if (_count == 0)
        {
            return [];
        }

        var result = new uint[_count];
        int pos = 0;
        for (int c = 0; c < _keys.Length; c++)
        {
            uint hi = (uint)_keys[c] << 16;
            _containers[c].CopyTo(hi, result, ref pos);
        }
        return result;
    }

    private static IContainer? IntersectContainers(IContainer a, IContainer b)
    {
        if (a is ArrayContainer aa && b is ArrayContainer ba)
        {
            return aa.Intersect(ba);
        }

        if (a is BitsetContainer ab && b is BitsetContainer bb)
        {
            return ab.Intersect(bb);
        }

        ArrayContainer arr = a as ArrayContainer ?? (ArrayContainer)b;
        BitsetContainer bit = a as BitsetContainer ?? (BitsetContainer)b;
        return arr.Intersect(bit);
    }

    private static IContainer UnionContainers(IContainer a, IContainer b)
    {
        if (a is ArrayContainer aa && b is ArrayContainer ba)
        {
            return aa.Union(ba);
        }

        if (a is BitsetContainer ab && b is BitsetContainer bb)
        {
            return ab.Union(bb);
        }

        ArrayContainer arr = a as ArrayContainer ?? (ArrayContainer)b;
        BitsetContainer bit = a as BitsetContainer ?? (BitsetContainer)b;
        return bit.Union(arr);
    }

    private interface IContainer
    {
        int Cardinality { get; }
        bool Contains(ushort lo);
        IContainer WithAdded(ushort lo);
        IContainer? WithRemoved(ushort lo);
        void CopyTo(uint hiShifted, uint[] dest, ref int pos);
    }

    private sealed class ArrayContainer(ushort[] values) : IContainer
    {
        public readonly ushort[] Values = values;
        public int Cardinality => Values.Length;

        public bool Contains(ushort lo) => Array.BinarySearch(Values, lo) >= 0;

        public IContainer WithAdded(ushort lo)
        {
            int idx = Array.BinarySearch(Values, lo);
            if (idx >= 0)
            {
                return this;
            }

            if (Values.Length >= ArrayMaxCardinality)
            {
                return ToBitset().WithAdded(lo);
            }

            int insertAt = ~idx;
            var next = new ushort[Values.Length + 1];
            Array.Copy(Values, 0, next, 0, insertAt);
            next[insertAt] = lo;
            Array.Copy(Values, insertAt, next, insertAt + 1, Values.Length - insertAt);
            return new ArrayContainer(next);
        }

        public IContainer? WithRemoved(ushort lo)
        {
            int idx = Array.BinarySearch(Values, lo);
            if (idx < 0)
            {
                return this;
            }

            if (Values.Length == 1)
            {
                return null;
            }

            var next = new ushort[Values.Length - 1];
            Array.Copy(Values, 0, next, 0, idx);
            Array.Copy(Values, idx + 1, next, idx, Values.Length - idx - 1);
            return new ArrayContainer(next);
        }

        public ArrayContainer? Intersect(ArrayContainer other)
        {
            ushort[] a = Values;
            ushort[] b = other.Values;
            var buf = new List<ushort>(Math.Min(a.Length, b.Length));
            int i = 0;
            int j = 0;
            while (i < a.Length && j < b.Length)
            {
                if (a[i] == b[j])
                {
                    buf.Add(a[i]);
                    i++;
                    j++;
                }
                else if (a[i] < b[j])
                {
                    i++;
                }
                else
                {
                    j++;
                }
            }
            return buf.Count == 0 ? null : new ArrayContainer([.. buf]);
        }

        public ArrayContainer? Intersect(BitsetContainer bitset)
        {
            var buf = new List<ushort>();
            foreach (ushort v in Values)
            {
                if (bitset.Contains(v))
                {
                    buf.Add(v);
                }
            }
            return buf.Count == 0 ? null : new ArrayContainer([.. buf]);
        }

        public IContainer Union(ArrayContainer other)
        {
            ushort[] a = Values;
            ushort[] b = other.Values;
            var buf = new List<ushort>(a.Length + b.Length);
            int i = 0;
            int j = 0;
            while (i < a.Length && j < b.Length)
            {
                if (a[i] == b[j])
                {
                    buf.Add(a[i]);
                    i++;
                    j++;
                }
                else if (a[i] < b[j])
                {
                    buf.Add(a[i++]);
                }
                else
                {
                    buf.Add(b[j++]);
                }
            }
            while (i < a.Length) buf.Add(a[i++]);
            while (j < b.Length) buf.Add(b[j++]);

            if (buf.Count <= ArrayMaxCardinality)
            {
                return new ArrayContainer([.. buf]);
            }

            return BitsetContainer.FromSorted(buf);
        }

        public BitsetContainer ToBitset()
        {
            var words = new ulong[BitsetWordCount];
            foreach (ushort v in Values)
            {
                words[v >> 6] |= 1UL << (v & 63);
            }
            return new BitsetContainer(words, Values.Length);
        }

        public void CopyTo(uint hiShifted, uint[] dest, ref int pos)
        {
            foreach (ushort v in Values)
            {
                dest[pos++] = hiShifted | v;
            }
        }
    }

    private sealed class BitsetContainer(ulong[] words, int cardinality) : IContainer
    {
        public readonly ulong[] Words = words;
        public int Cardinality { get; } = cardinality;

        public static BitsetContainer FromSorted(IEnumerable<ushort> sorted)
        {
            var words = new ulong[BitsetWordCount];
            int count = 0;
            foreach (ushort v in sorted)
            {
                int w = v >> 6;
                ulong mask = 1UL << (v & 63);
                if ((words[w] & mask) == 0)
                {
                    words[w] |= mask;
                    count++;
                }
            }
            return new BitsetContainer(words, count);
        }

        public bool Contains(ushort lo) => (Words[lo >> 6] & (1UL << (lo & 63))) != 0;

        public IContainer WithAdded(ushort lo)
        {
            int w = lo >> 6;
            ulong mask = 1UL << (lo & 63);
            if ((Words[w] & mask) != 0)
            {
                return this;
            }

            var next = (ulong[])Words.Clone();
            next[w] |= mask;
            return new BitsetContainer(next, Cardinality + 1);
        }

        public IContainer? WithRemoved(ushort lo)
        {
            int w = lo >> 6;
            ulong mask = 1UL << (lo & 63);
            if ((Words[w] & mask) == 0)
            {
                return this;
            }

            int nextCard = Cardinality - 1;
            if (nextCard == 0)
            {
                return null;
            }

            var next = (ulong[])Words.Clone();
            next[w] &= ~mask;
            if (nextCard <= ArrayMaxCardinality)
            {
                return ToArrayContainer(next, nextCard);
            }

            return new BitsetContainer(next, nextCard);
        }

        public IContainer? Intersect(BitsetContainer other)
        {
            var next = new ulong[BitsetWordCount];
            int card = 0;
            for (int i = 0; i < BitsetWordCount; i++)
            {
                ulong v = Words[i] & other.Words[i];
                next[i] = v;
                if (v != 0)
                {
                    card += BitOperations.PopCount(v);
                }
            }

            if (card == 0) return null;
            if (card <= ArrayMaxCardinality) return ToArrayContainer(next, card);
            return new BitsetContainer(next, card);
        }

        public BitsetContainer Union(BitsetContainer other)
        {
            var next = new ulong[BitsetWordCount];
            int card = 0;
            for (int i = 0; i < BitsetWordCount; i++)
            {
                ulong v = Words[i] | other.Words[i];
                next[i] = v;
                if (v != 0)
                {
                    card += BitOperations.PopCount(v);
                }
            }
            return new BitsetContainer(next, card);
        }

        public BitsetContainer Union(ArrayContainer arr)
        {
            var next = (ulong[])Words.Clone();
            int card = Cardinality;
            foreach (ushort v in arr.Values)
            {
                int w = v >> 6;
                ulong mask = 1UL << (v & 63);
                if ((next[w] & mask) == 0)
                {
                    next[w] |= mask;
                    card++;
                }
            }
            return new BitsetContainer(next, card);
        }

        public void CopyTo(uint hiShifted, uint[] dest, ref int pos)
        {
            for (int i = 0; i < BitsetWordCount; i++)
            {
                ulong word = Words[i];
                while (word != 0)
                {
                    int tz = BitOperations.TrailingZeroCount(word);
                    dest[pos++] = hiShifted | (uint)((i << 6) + tz);
                    word &= word - 1;
                }
            }
        }

        private static ArrayContainer ToArrayContainer(ulong[] words, int card)
        {
            var arr = new ushort[card];
            int pos = 0;
            for (int i = 0; i < BitsetWordCount; i++)
            {
                ulong word = words[i];
                while (word != 0)
                {
                    int tz = BitOperations.TrailingZeroCount(word);
                    arr[pos++] = (ushort)((i << 6) + tz);
                    word &= word - 1;
                }
            }
            return new ArrayContainer(arr);
        }
    }
}
