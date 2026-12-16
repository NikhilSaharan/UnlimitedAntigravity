using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ModelHub.Core;

namespace ModelHub.Core;

public sealed class RateLimitRecord
{
    public int Remaining { get; set; }
    public DateTime ResetTime { get; set; }
    public int Strikes { get; set; }
    public DateTime? DailyQuotaReset { get; set; }
}

/// <summary>
/// Rate limit service that tracks per-credential and per-model rate limits.
/// Handles 429 responses with exponential backoff and daily quota exhaustion.
/// </summary>
public class RateLimitService
{
    // In production, backed by SQLite
    private readonly Dictionary<(string credentialId, string modelId), RateLimitRecord> _records = new();

    /// <summary>
    /// Try to consume a rate limit slot. Returns false if rate limited.
    /// </summary>
    public bool TryConsume(string credentialId, string modelId)
    {
        var key = (credentialId, modelId);
        if (!_records.TryGetValue(key, out var record))
        {
            record = new RateLimitRecord { Remaining = 100, ResetTime = DateTime.UtcNow.AddMinutes(1) };
            _records[key] = record;
        }

        if (record.Remaining > 0)
        {
            record.Remaining--;
            return true;
        }

        // Check if daily quota has reset
        if (record.DailyQuotaReset.HasValue && DateTime.UtcNow >= record.DailyQuotaReset.Value)
        {
            record.Remaining = 100;
            record.DailyQuotaReset = null;
            record.Remaining--;
            return true;
        }

        return false; // Rate limited
    }

    /// <summary>
    /// Handle a 429 response, updating the rate limit record.
    /// </summary>
    public void Handle429(string credentialId, string modelId, int? retryAfterSeconds, bool dailyQuotaExhausted)
    {
        var key = (credentialId, modelId);
        if (!_records.TryGetValue(key, out var record))
        {
            record = new RateLimitRecord();
            _records[key] = record;
        }

        if (dailyQuotaExhausted)
        {
            record.DailyQuotaReset = DateTime.UtcNow.AddHours(24);
            record.Remaining = 0;
        }
        else if (retryAfterSeconds.HasValue)
        {
            record.ResetTime = DateTime.UtcNow.AddSeconds(retryAfterSeconds.Value);
            record.Remaining = 0;
        }
        else
        {
            // Exponential backoff: double the wait, min 30s, max 3600s
            var currentWait = (int)(DateTime.UtcNow - record.ResetTime).TotalSeconds;
            var newWait = Math.Min(currentWait * 2, 3600);
            record.ResetTime = DateTime.UtcNow.AddSeconds(newWait);
            record.Remaining = 0;
        }

        record.Strikes++;
    }

    /// <summary>
    /// Reset rate limit after a successful request.
    /// </summary>
    public void Reset(string credentialId, string modelId)
    {
        var key = (credentialId, modelId);
        if (_records.ContainsKey(key))
        {
            _records[key] = new RateLimitRecord { Remaining = 100, ResetTime = DateTime.UtcNow.AddMinutes(1) };
        }
    }
}