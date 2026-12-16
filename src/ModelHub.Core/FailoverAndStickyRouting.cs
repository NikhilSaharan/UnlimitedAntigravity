using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace ModelHub.Core;

/// <summary>
/// Scope of a failover cooldown penalty.
/// </summary>
public enum CooldownScope
{
    None,
    CredentialAndModel,
    WholeCredential,
    GlobalModel
}

/// <summary>
/// Full routing/cooldown decision derived from an upstream response.
/// </summary>
public sealed record FailoverDecision
{
    public FailoverAction Action { get; init; }
    public CooldownScope Scope { get; init; } = CooldownScope.None;
    public int CooldownSeconds { get; init; }
    public string Reason { get; init; } = string.Empty;
    public bool ShouldRetry => Action != FailoverAction.ReturnToClient;
}

/// <summary>
/// Implements the complete 13-row failover matrix from the specification,
/// including persistent 429 escalation (2m -> 10m -> 1h -> 24h).
/// </summary>
public static class FailoverPolicy
{
    private static readonly int[] RateLimitLadderSeconds = [120, 600, 3600, 86400];

    public static FailoverDecision Evaluate(UpstreamResponse response, int priorStrikes = 0)
    {
        ArgumentNullException.ThrowIfNull(response);

        var errorType = response.UpstreamError;
        var status = response.StatusCode ?? 0;

        // 1. Client cancelled -> never retry
        if (errorType == UpstreamErrorType.Cancelled)
        {
            return new FailoverDecision
            {
                Action = FailoverAction.ReturnToClient,
                Reason = "cancelled"
            };
        }

        // 2. Model-specific 400 (unsupported tools/context) -> try a different model
        if (errorType == UpstreamErrorType.ModelSpecificBadRequest)
        {
            return new FailoverDecision
            {
                Action = FailoverAction.TryDifferentModel,
                Scope = CooldownScope.CredentialAndModel,
                CooldownSeconds = 60,
                Reason = "model_specific_bad_request"
            };
        }

        // 3. Generic 400 Bad Request -> return to client immediately
        if (errorType == UpstreamErrorType.BadRequest ||
            (status == 400 && errorType is UpstreamErrorType.None or UpstreamErrorType.Unknown))
        {
            return new FailoverDecision
            {
                Action = FailoverAction.ReturnToClient,
                Reason = "bad_request"
            };
        }

        // 4. Invalid key (401 or invalid-key body on 400/403) -> mark credential invalid
        if (errorType == UpstreamErrorType.InvalidKey || status == 401)
        {
            return new FailoverDecision
            {
                Action = FailoverAction.MarkKeyInvalid,
                Scope = CooldownScope.WholeCredential,
                Reason = "invalid_key"
            };
        }

        // 5. 402 Payment Required -> cool down whole credential for 24h
        if (errorType == UpstreamErrorType.PaymentRequired || status == 402)
        {
            return new FailoverDecision
            {
                Action = FailoverAction.CoolDownModel,
                Scope = CooldownScope.WholeCredential,
                CooldownSeconds = 86400,
                Reason = "payment_required"
            };
        }

        // 6. 403 ModelNotAllowed -> cool down model for 24h (or mark invalid if unclassified 403)
        if (errorType == UpstreamErrorType.ModelNotAllowed)
        {
            return new FailoverDecision
            {
                Action = FailoverAction.CoolDownModel,
                Scope = CooldownScope.CredentialAndModel,
                CooldownSeconds = 86400,
                Reason = "model_not_allowed"
            };
        }

        if (status == 403)
        {
            return new FailoverDecision
            {
                Action = FailoverAction.MarkKeyInvalid,
                Scope = CooldownScope.WholeCredential,
                Reason = "forbidden"
            };
        }

        // 7. 404 / 410 Model Unavailable -> disable model & trigger background catalog refresh
        if (errorType == UpstreamErrorType.ModelUnavailable || status is 404 or 410)
        {
            return new FailoverDecision
            {
                Action = FailoverAction.MarkModelUnavailable,
                Scope = CooldownScope.GlobalModel,
                Reason = "model_unavailable"
            };
        }

        // 8. 413 / 422 PayloadTooLarge -> try a different model
        if (errorType == UpstreamErrorType.PayloadTooLarge || status is 413 or 422)
        {
            return new FailoverDecision
            {
                Action = FailoverAction.TryDifferentModel,
                Scope = CooldownScope.CredentialAndModel,
                CooldownSeconds = 60,
                Reason = "payload_too_large"
            };
        }

        // 9. Daily quota exhausted -> 24h cooldown
        if (errorType == UpstreamErrorType.DailyQuotaExhausted)
        {
            return new FailoverDecision
            {
                Action = FailoverAction.EscalateRateLimit,
                Scope = CooldownScope.CredentialAndModel,
                CooldownSeconds = response.RetryAfterSeconds.HasValue
                    ? Math.Clamp(response.RetryAfterSeconds.Value, 1, 86400)
                    : 86400,
                Reason = "daily_quota_exhausted"
            };
        }

        // 10. 429 Rate Limit -> Retry-After if present, else ladder: 2m -> 10m -> 1h -> 24h
        if (errorType == UpstreamErrorType.RateLimitMinute || status == 429)
        {
            if (response.RetryAfterSeconds.HasValue)
            {
                return new FailoverDecision
                {
                    Action = FailoverAction.CoolDownModel,
                    Scope = CooldownScope.CredentialAndModel,
                    CooldownSeconds = Math.Clamp(response.RetryAfterSeconds.Value, 1, 86400),
                    Reason = "rate_limit_retry_after"
                };
            }

            var ladderIdx = Math.Clamp(priorStrikes, 0, RateLimitLadderSeconds.Length - 1);
            return new FailoverDecision
            {
                Action = FailoverAction.EscalateRateLimit,
                Scope = CooldownScope.CredentialAndModel,
                CooldownSeconds = RateLimitLadderSeconds[ladderIdx],
                Reason = "rate_limit_escalated"
            };
        }

        // 11. 408 / 409 / 5xx Timeout or Server Error -> 90s cooldown
        if (errorType == UpstreamErrorType.TimeoutOrServerError || status == 408 || status == 409 || status >= 500)
        {
            return new FailoverDecision
            {
                Action = FailoverAction.CoolDownModel,
                Scope = CooldownScope.CredentialAndModel,
                CooldownSeconds = 90,
                Reason = "timeout_or_server_error"
            };
        }

        // 12. Network error -> short 60s cooldown, try next
        if (errorType == UpstreamErrorType.NetworkError)
        {
            return new FailoverDecision
            {
                Action = FailoverAction.CoolDownModel,
                Scope = CooldownScope.CredentialAndModel,
                CooldownSeconds = 60,
                Reason = "network_error"
            };
        }

        // 13. Fallback unknown -> try next with 60s cooldown
        return new FailoverDecision
        {
            Action = FailoverAction.TryNext,
            Scope = CooldownScope.CredentialAndModel,
            CooldownSeconds = 60,
            Reason = "unknown_error"
        };
    }
}

/// <summary>
/// Tracks sticky model routes across multi-turn agent tool-calling loops using
/// explicit session IDs, tool_call_id links, or conversation root hashes (never stores raw prompt text).
/// </summary>
public sealed class StickySessionManager
{
    private readonly TimeSpan _ttl;
    private readonly int _maxEntries;
    private readonly Dictionary<string, StickyEntry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public StickySessionManager(TimeSpan? ttl = null, int maxEntries = 2000)
    {
        _ttl = ttl ?? TimeSpan.FromMinutes(30);
        _maxEntries = Math.Max(16, maxEntries);
    }

    public StickyBinding? TryResolve(ChatRequest request, string? explicitSessionId = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        var keys = ComputeLookupKeys(request, explicitSessionId);
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            foreach (var key in keys)
            {
                if (_entries.TryGetValue(key, out var entry))
                {
                    if (now <= entry.ExpiresAtUtc)
                    {
                        entry.ExpiresAtUtc = now + _ttl;
                        return entry.Binding;
                    }
                    _entries.Remove(key);
                }
            }
        }
        return null;
    }

    public void Record(
        ChatRequest request,
        StickyBinding binding,
        IReadOnlyList<ToolCallInfo>? returnedToolCalls = null,
        string? explicitSessionId = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(binding);

        var keys = ComputeLookupKeys(request, explicitSessionId);
        if (returnedToolCalls is not null)
        {
            foreach (var tc in returnedToolCalls)
            {
                if (!string.IsNullOrWhiteSpace(tc.Id))
                {
                    keys.Add($"tc:{tc.Id}");
                }
            }
        }

        if (keys.Count == 0)
        {
            return;
        }

        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (_entries.Count >= _maxEntries)
            {
                PruneExpiredOrOldest(now);
            }

            foreach (var key in keys)
            {
                _entries[key] = new StickyEntry(binding, now + _ttl);
            }
        }
    }

    private static List<string> ComputeLookupKeys(ChatRequest request, string? explicitSessionId)
    {
        var keys = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitSessionId))
        {
            keys.Add($"sid:{explicitSessionId.Trim()}");
        }

        // Link via any tool_call_id from assistant/tool messages in conversation
        for (int i = request.Messages.Count - 1; i >= 0; i--)
        {
            var msg = request.Messages[i];
            if (!string.IsNullOrWhiteSpace(msg.ToolCallId))
            {
                keys.Add($"tc:{msg.ToolCallId}");
            }
        }

        // Link via hashed conversation root (requested virtual model + first 2 messages)
        if (request.Messages.Count > 0)
        {
            var sb = new StringBuilder();
            sb.Append(request.Model ?? "auto").Append('|');
            var count = Math.Min(2, request.Messages.Count);
            for (int i = 0; i < count; i++)
            {
                var m = request.Messages[i];
                sb.Append(m.Role).Append(':');
                if (m.Content is { ValueKind: not JsonValueKind.Undefined } el)
                {
                    sb.Append(el.GetRawText());
                }
                sb.Append('|');
            }

            var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            keys.Add($"conv:{Convert.ToHexString(hashBytes)}");
        }

        return keys;
    }

    private void PruneExpiredOrOldest(DateTime now)
    {
        var expired = new List<string>();
        foreach (var kvp in _entries)
        {
            if (now > kvp.Value.ExpiresAtUtc)
            {
                expired.Add(kvp.Key);
            }
        }

        foreach (var key in expired)
        {
            _entries.Remove(key);
        }

        if (_entries.Count >= _maxEntries)
        {
            string? oldestKey = null;
            var oldestTime = DateTime.MaxValue;
            foreach (var kvp in _entries)
            {
                if (kvp.Value.ExpiresAtUtc < oldestTime)
                {
                    oldestTime = kvp.Value.ExpiresAtUtc;
                    oldestKey = kvp.Key;
                }
            }
            if (oldestKey is not null)
            {
                _entries.Remove(oldestKey);
            }
        }
    }

    private sealed class StickyEntry
    {
        public StickyBinding Binding { get; }
        public DateTime ExpiresAtUtc { get; set; }

        public StickyEntry(StickyBinding binding, DateTime expiresAtUtc)
        {
            Binding = binding;
            ExpiresAtUtc = expiresAtUtc;
        }
    }
}

public sealed record StickyBinding(string Provider, string ModelId, string CredentialId);
