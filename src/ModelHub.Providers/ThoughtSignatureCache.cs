using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace ModelHub.Providers;

/// <summary>
/// Caches Gemini thinking model thought signatures by tool-call ID and by name+arguments.
/// Enforces 30-minute TTL and 5000 max entries.
/// </summary>
public sealed class ThoughtSignatureCache
{
    private readonly TimeSpan _ttl;
    private readonly int _maxEntries;
    private readonly ConcurrentDictionary<string, CacheEntry> _byId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CacheEntry> _byNameArgs = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    private sealed record CacheEntry(string Signature, DateTimeOffset ExpiresAt, long Sequence);
    private long _sequence;

    public ThoughtSignatureCache(TimeSpan? ttl = null, int maxEntries = 5000, TimeProvider? timeProvider = null)
    {
        _ttl = ttl ?? TimeSpan.FromMinutes(30);
        _maxEntries = maxEntries > 0 ? maxEntries : 5000;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public void Set(string? toolCallId, string? name, string? arguments, string signature)
    {
        if (string.IsNullOrEmpty(signature))
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        var expiresAt = now.Add(_ttl);
        var seq = System.Threading.Interlocked.Increment(ref _sequence);
        var entry = new CacheEntry(signature, expiresAt, seq);

        if (!string.IsNullOrEmpty(toolCallId))
        {
            _byId[toolCallId] = entry;
            EvictIfNeeded(_byId, now);
        }

        if (!string.IsNullOrEmpty(name))
        {
            var key = BuildNameArgsKey(name, arguments);
            _byNameArgs[key] = entry;
            EvictIfNeeded(_byNameArgs, now);
        }
    }

    public string? TryGet(string? toolCallId, string? name, string? arguments)
    {
        var now = _timeProvider.GetUtcNow();

        if (!string.IsNullOrEmpty(toolCallId) && _byId.TryGetValue(toolCallId, out var byIdEntry))
        {
            if (byIdEntry.ExpiresAt > now)
            {
                return byIdEntry.Signature;
            }
            _byId.TryRemove(toolCallId, out _);
        }

        if (!string.IsNullOrEmpty(name))
        {
            var key = BuildNameArgsKey(name, arguments);
            if (_byNameArgs.TryGetValue(key, out var byNameEntry))
            {
                if (byNameEntry.ExpiresAt > now)
                {
                    return byNameEntry.Signature;
                }
                _byNameArgs.TryRemove(key, out _);
            }
        }

        return null;
    }

    public int Count => _byId.Count;

    private static string BuildNameArgsKey(string name, string? arguments) =>
        $"{name}\0{arguments ?? string.Empty}";

    private void EvictIfNeeded(ConcurrentDictionary<string, CacheEntry> dict, DateTimeOffset now)
    {
        if (dict.Count <= _maxEntries)
        {
            return;
        }

        // First remove expired entries
        foreach (var kvp in dict)
        {
            if (kvp.Value.ExpiresAt <= now)
            {
                dict.TryRemove(kvp.Key, out _);
            }
        }

        if (dict.Count <= _maxEntries)
        {
            return;
        }

        // Evict oldest entries down to maxEntries
        var toRemove = dict.Count - _maxEntries;
        var oldest = dict
            .OrderBy(kvp => kvp.Value.Sequence)
            .Take(toRemove)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in oldest)
        {
            dict.TryRemove(key, out _);
        }
    }
}
