using System;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelHub.Core;

namespace ModelHub.Providers;

/// <summary>
/// Maps HTTP responses, headers, and bodies to typed upstream errors and key statuses.
/// </summary>
public static partial class UpstreamErrorMapper
{
    [GeneratedRegex(@"(sk-[a-zA-Z0-9_-]{12,}|gsk_[a-zA-Z0-9_-]{12,}|nvapi-[a-zA-Z0-9_-]{12,}|hf_[a-zA-Z0-9_-]{12,}|AIza[0-9A-Za-z_-]{20,})", RegexOptions.Compiled)]
    private static partial Regex ApiKeyRegex();

    [GeneratedRegex(@"Bearer\s+[^\s""]+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BearerRegex();

    /// <summary>
    /// Redacts known API key patterns and bearer tokens from error strings.
    /// </summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var redacted = ApiKeyRegex().Replace(text, "[REDACTED_KEY]");
        redacted = BearerRegex().Replace(redacted, "Bearer [REDACTED]");
        return redacted;
    }

    /// <summary>
    /// Classifies a key-check HTTP response into KeyStatus.
    /// Only 401 or a body clearly stating an invalid key marks Invalid.
    /// Network errors / 5xx / 429 mark Unknown.
    /// </summary>
    public static KeyStatus ClassifyKeyStatus(HttpStatusCode statusCode, string? responseBody)
    {
        if ((int)statusCode >= 200 && (int)statusCode < 300)
        {
            return KeyStatus.Valid;
        }

        if (statusCode == HttpStatusCode.Unauthorized)
        {
            return KeyStatus.Invalid;
        }

        if (!string.IsNullOrWhiteSpace(responseBody) && LooksLikeInvalidKeyBody(responseBody))
        {
            return KeyStatus.Invalid;
        }

        return KeyStatus.Unknown;
    }

    /// <summary>
    /// Maps an HTTP error status, headers, and body into a typed UpstreamErrorType.
    /// </summary>
    public static UpstreamErrorType ClassifyHttpError(int statusCode, string? body, HttpResponseHeaders? headers = null)
    {
        if (statusCode == 401)
        {
            return UpstreamErrorType.InvalidKey;
        }

        if (statusCode == 400)
        {
            if (!string.IsNullOrWhiteSpace(body) && LooksLikeInvalidKeyBody(body))
            {
                return UpstreamErrorType.InvalidKey;
            }

            if (!string.IsNullOrWhiteSpace(body) && LooksLikeModelSpecificBadRequest(body))
            {
                return UpstreamErrorType.ModelSpecificBadRequest;
            }

            return UpstreamErrorType.BadRequest;
        }

        if (statusCode == 402)
        {
            return UpstreamErrorType.PaymentRequired;
        }

        if (statusCode == 403)
        {
            if (!string.IsNullOrWhiteSpace(body) && LooksLikeInvalidKeyBody(body))
            {
                return UpstreamErrorType.InvalidKey;
            }
            return UpstreamErrorType.ModelNotAllowed;
        }

        if (statusCode == 404 || statusCode == 410)
        {
            return UpstreamErrorType.ModelUnavailable;
        }

        if (statusCode == 413 || statusCode == 422)
        {
            return UpstreamErrorType.PayloadTooLarge;
        }

        if (statusCode == 408 || statusCode == 409 || statusCode >= 500)
        {
            return UpstreamErrorType.TimeoutOrServerError;
        }

        if (statusCode == 429)
        {
            if (!string.IsNullOrWhiteSpace(body) &&
                (body.Contains("limit: 0", StringComparison.OrdinalIgnoreCase) ||
                 body.Contains("limit:0", StringComparison.OrdinalIgnoreCase) ||
                 body.Contains("limit of 0", StringComparison.OrdinalIgnoreCase) ||
                 body.Contains("quota is 0", StringComparison.OrdinalIgnoreCase)))
            {
                return UpstreamErrorType.ModelUnavailable;
            }

            if (!string.IsNullOrWhiteSpace(body) &&
                (body.Contains("daily", StringComparison.OrdinalIgnoreCase) ||
                 body.Contains("quota", StringComparison.OrdinalIgnoreCase) && body.Contains("exhaust", StringComparison.OrdinalIgnoreCase) ||
                 body.Contains("per day", StringComparison.OrdinalIgnoreCase) ||
                 body.Contains("RPD", StringComparison.Ordinal)))
            {
                return UpstreamErrorType.DailyQuotaExhausted;
            }

            return UpstreamErrorType.RateLimitMinute;
        }

        return UpstreamErrorType.Unknown;
    }

    /// <summary>
    /// Extracts Retry-After in seconds if present on response headers.
    /// </summary>
    public static int? ParseRetryAfterSeconds(HttpResponseHeaders? headers)
    {
        if (headers?.RetryAfter is null)
        {
            return null;
        }

        if (headers.RetryAfter.Delta.HasValue)
        {
            return Math.Max(1, (int)Math.Ceiling(headers.RetryAfter.Delta.Value.TotalSeconds));
        }

        if (headers.RetryAfter.Date.HasValue)
        {
            var delta = headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow;
            return Math.Max(1, (int)Math.Ceiling(delta.TotalSeconds));
        }

        return null;
    }

    /// <summary>
    /// Extracts a human-readable error message from a JSON error body.
    /// </summary>
    public static string ExtractErrorMessage(string? body, HttpStatusCode statusCode)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return $"HTTP {(int)statusCode} ({statusCode})";
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("error", out var err))
                {
                    if (err.ValueKind == JsonValueKind.Object &&
                        err.TryGetProperty("message", out var msg) &&
                        msg.ValueKind == JsonValueKind.String)
                    {
                        return Redact(msg.GetString());
                    }
                    if (err.ValueKind == JsonValueKind.String)
                    {
                        return Redact(err.GetString());
                    }
                }
                if (doc.RootElement.TryGetProperty("message", out var topMsg) &&
                    topMsg.ValueKind == JsonValueKind.String)
                {
                    return Redact(topMsg.GetString());
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to redacted body snippet
        }

        var snippet = body.Length > 300 ? body[..300] + "..." : body;
        return Redact(snippet);
    }

    private static bool LooksLikeInvalidKeyBody(string body)
    {
        return body.Contains("invalid_api_key", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("invalid api key", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("incorrect api key", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("api key not valid", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("authentication_error", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("invalid token", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeModelSpecificBadRequest(string body)
    {
        return body.Contains("does not support tools", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("tool_choice", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("maximum context length", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("model is overloaded", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("not supported for this model", StringComparison.OrdinalIgnoreCase);
    }
}
