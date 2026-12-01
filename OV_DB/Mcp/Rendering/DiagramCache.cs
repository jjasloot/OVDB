#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace OV_DB.Mcp.Rendering;

/// <summary>
/// The last few rendered diagrams, so a model that asks for the same picture twice (they do) does
/// not make the server read the geometry twice. Deliberately tiny: a picture is a few hundred
/// kilobytes and this is a convenience, not a store.
/// </summary>
public sealed class DiagramCache(TimeProvider timeProvider)
{
    private const int Capacity = 16;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, object Value)> _entries = [];

    public bool TryGet<T>(string key, out T value) where T : class
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry) && timeProvider.GetUtcNow() - entry.At < Lifetime && entry.Value is T typed)
            {
                value = typed;
                return true;
            }
        }
        value = null!;
        return false;
    }

    public void Set(string key, object value)
    {
        lock (_gate)
        {
            var now = timeProvider.GetUtcNow();
            foreach (var stale in _entries.Where(e => now - e.Value.At >= Lifetime).Select(e => e.Key).ToList())
            {
                _entries.Remove(stale);
            }
            while (_entries.Count >= Capacity)
            {
                _entries.Remove(_entries.MinBy(e => e.Value.At).Key);
            }
            _entries[key] = (now, value);
        }
    }
}
