using System.Diagnostics.CodeAnalysis;

namespace PCL;

/// <summary>线程安全的有界 LRU 缓存，超限自动淘汰最久未访问项。</summary>
public sealed class BoundedLruCache<TKey, TValue> where TKey : notnull
{
    private readonly int _maxCapacity;
    private readonly object _sync = new();
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _map;
    private readonly LinkedList<Entry> _list = new();

    private sealed class Entry(TKey key, TValue value)
    {
        public TKey Key { get; } = key;
        public TValue Value { get; set; } = value;
    }

    public BoundedLruCache(int maxCapacity, IEqualityComparer<TKey>? comparer = null)
    {
        if (maxCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(maxCapacity));
        _maxCapacity = maxCapacity;
        _map = new Dictionary<TKey, LinkedListNode<Entry>>(comparer);
    }

    public int MaxCapacity => _maxCapacity;

    public int Count
    {
        get { lock (_sync) return _map.Count; }
    }

    public TValue this[TKey key]
    {
        get
        {
            if (TryGetValue(key, out var value)) return value;
            throw new KeyNotFoundException($"Key not found in BoundedLruCache: {key}");
        }
        set
        {
            lock (_sync)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    node.Value.Value = value;
                    _list.Remove(node);
                    _list.AddFirst(node);
                    return;
                }
                var added = _list.AddFirst(new Entry(key, value));
                _map[key] = added;
                EvictExcessLocked(_maxCapacity);
            }
        }
    }

    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _list.Remove(node);
                _list.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    public bool ContainsKey(TKey key)
    {
        lock (_sync) return _map.ContainsKey(key);
    }

    public void Clear()
    {
        lock (_sync)
        {
            _map.Clear();
            _list.Clear();
        }
    }

    public void TrimTo(int maxKeep)
    {
        if (maxKeep < 0) maxKeep = 0;
        lock (_sync) EvictExcessLocked(maxKeep);
    }

    private void EvictExcessLocked(int limit)
    {
        while (_map.Count > limit && _list.Last is { } tail)
        {
            _list.RemoveLast();
            _map.Remove(tail.Value.Key);
        }
    }
}
