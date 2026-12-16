using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using ModelHub.Core;

namespace ModelHub.Core;

/// <summary>
/// Classifies HTTP status codes and provider-specific error patterns
/// into standardized ModelHub error types.
/// </summary>
public static class ErrorClassifier
{
    /// <summary>
    /// Classify an HTTP response into a result type.
    /// </summary>
    /// <param name="response">The upstream response to classify.</param>
    /// <returns>A <see cref="FailoverAction"/> indicating what to do next.</returns>
    public static FailoverAction Classify(UpstreamResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return FailoverPolicy.Evaluate(response).Action;
    }
}

/// <summary>
/// Actions to take during failover.
/// </summary>
public enum FailoverAction
{
    /// <summary>
    /// Return error to client, no retry.
    /// </summary>
    ReturnToClient,

    /// <summary>
    /// Mark key as invalid, try next key/provider.
    /// </summary>
    MarkKeyInvalid,

    /// <summary>
    /// Cool down the current model/credential.
    /// </summary>
    CoolDownModel,

    /// <summary>
    /// Mark model as unavailable, try next model, refresh list.
    /// </summary>
    MarkModelUnavailable,

    /// <summary>
    /// Try a different model.
    /// </summary>
    TryDifferentModel,

    /// <summary>
    /// Escalate rate limit handling.
    /// </summary>
    EscalateRateLimit,

    /// <summary>
    /// Try next model/provider.
    /// </summary>
    TryNext
}

/// <summary>
/// Rate limit manager tracks cooldowns per credential+model combination.
/// </summary>
public static class RateLimitManager
{
    // In production: this would be backed by the SQLite database
    // For now, we use an in-memory dictionary with simple expiry
    private static readonly Dictionary<string, DateTime> _cooldowns = new();

    /// <summary>
    /// Check if a credential+model is currently on cooldown.
    /// </summary>
    /// <param name="credentialId">Identifier for the credential.</param>
    /// <param name="modelId">Identifier for the model.</param>
    /// <returns>True if on cooldown, false otherwise.</returns>
    public static bool IsOnCooldown(string credentialId, string modelId)
    {
        var key = $"{credentialId}:{modelId}";
        if (_cooldowns.TryGetValue(key, out var until) && DateTime.UtcNow < until)
        {
            return true;
        }
        _cooldowns.Remove(key);
        return false;
    }

    /// <summary>
    /// Set a cooldown for a credential+model combination.
    /// </summary>
    /// <param name="credentialId">Identifier for the credential.</param>
    /// <param name="modelId">Identifier for the model.</param>
    /// <param "seconds">Number of seconds to cooldown.</param>
    public static void SetCooldown(string credentialId, string modelId, int seconds)
    {
        var key = $"{credentialId}:{modelId}";
        _cooldowns[key] = DateTime.UtcNow.AddSeconds(seconds);
    }
}

/// <summary>
/// Fallback loop that implements the failover rules from the spec.
/// </summary>
public static class FallbackLoop
{
    /// <summary>
    /// Process a provider response and determine the next action.
    /// Implements the complete failover matrix from the build spec.
    /// </summary>
    /// <param name="response">The upstream response from the provider.</param>
    /// <param name="currentModel">The currently selected model ID.</param>
    /// <param name="attempt">Current attempt number (1-based).</param>
    /// <param name="maxAttempts">Maximum number of attempts allowed.</param>
    /// <param name="cooldownUntil">Output parameter: when to next try this model.</param>
    /// <returns>The failover action to take.</returns>
    public static FailoverAction ProcessResponse(
        UpstreamResponse response,
        string currentModel,
        int attempt,
        int maxAttempts,
        out DateTime? cooldownUntil)
    {
        ArgumentNullException.ThrowIfNull(response);
        cooldownUntil = null;
        var action = ErrorClassifier.Classify(response);

        switch (action)
        {
            case FailoverAction.ReturnToClient:
                return FailoverAction.ReturnToClient;

            case FailoverAction.MarkKeyInvalid:
                cooldownUntil = null;
                return FailoverAction.MarkKeyInvalid;

            case FailoverAction.MarkModelUnavailable:
                cooldownUntil = null;
                return FailoverAction.MarkModelUnavailable;

            case FailoverAction.TryDifferentModel:
                cooldownUntil = null;
                return FailoverAction.TryDifferentModel;

            case FailoverAction.CoolDownModel when attempt < maxAttempts:
                cooldownUntil = DateTime.UtcNow.AddSeconds(90);
                return FailoverAction.CoolDownModel;

            case FailoverAction.CoolDownModel:
                // Max attempts reached for this model
                cooldownUntil = DateTime.UtcNow.AddSeconds(90);
                return FailoverAction.ReturnToClient;

            case FailoverAction.EscalateRateLimit:
                // Use Retry-After or default escalation
                int retryAfter = 120; // 2 minutes default
                if (int.TryParse(response.RawResponse?.Split("Retry-After:")?.LastOrDefault()?.Split('\n')?[0], out int parsed))
                {
                    retryAfter = parsed;
                }
                cooldownUntil = DateTime.UtcNow.AddSeconds(retryAfter);
                return FailoverAction.EscalateRateLimit;

            case FailoverAction.TryNext:
                cooldownUntil = null;
                return FailoverAction.TryNext;

            default:
                cooldownUntil = null;
                return FailoverAction.TryNext;
        }
    }
}