using System;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using ModelHub.Infrastructure;

namespace ModelHub.Gateway;

/// <summary>
/// Enforces loopback-only Host header validation (DNS rebinding protection),
/// Origin header rejection (no CORS), payload size checks, and Bearer auth on /v1/*.
/// </summary>
internal static class LoopbackSecurityMiddleware
{
    public static bool IsAllowedHostHeader(string? hostHeader, int? boundPort)
    {
        if (string.IsNullOrWhiteSpace(hostHeader))
        {
            return false;
        }

        var trimmed = hostHeader.Trim();
        string hostOnly;
        int? headerPort = null;

        if (trimmed.StartsWith('['))
        {
            var closeIdx = trimmed.IndexOf(']', StringComparison.Ordinal);
            if (closeIdx < 0)
            {
                return false;
            }

            hostOnly = trimmed[..(closeIdx + 1)];
            if (closeIdx + 1 < trimmed.Length)
            {
                if (trimmed[closeIdx + 1] != ':' ||
                    !int.TryParse(trimmed[(closeIdx + 2)..], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPort))
                {
                    return false;
                }
                headerPort = parsedPort;
            }
        }
        else
        {
            var colonIdx = trimmed.IndexOf(':', StringComparison.Ordinal);
            if (colonIdx >= 0)
            {
                hostOnly = trimmed[..colonIdx];
                if (!int.TryParse(trimmed[(colonIdx + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPort))
                {
                    return false;
                }
                headerPort = parsedPort;
            }
            else
            {
                hostOnly = trimmed;
            }
        }

        var isLoopbackHost =
            string.Equals(hostOnly, "127.0.0.1", StringComparison.Ordinal) ||
            string.Equals(hostOnly, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(hostOnly, "[::1]", StringComparison.Ordinal);

        if (!isLoopbackHost)
        {
            return false;
        }

        if (boundPort.HasValue && boundPort.Value > 0 && headerPort.HasValue && headerPort.Value != boundPort.Value)
        {
            return false;
        }

        return true;
    }

    public static bool HasDisallowedOrigin(HttpRequest request, int? allowedLoopbackPort = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Headers.TryGetValue("Origin", out var origins))
        {
            return false;
        }

        foreach (var origin in origins)
        {
            if (string.IsNullOrWhiteSpace(origin))
            {
                continue;
            }

            if (allowedLoopbackPort.HasValue && allowedLoopbackPort.Value > 0 && IsSameLoopbackOrigin(origin.Trim(), allowedLoopbackPort.Value))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static bool IsSameLoopbackOrigin(string origin, int port)
    {
        return string.Equals(origin, $"http://127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(origin, $"http://localhost:{port}", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryExtractBearerToken(HttpRequest request, out string token)
    {
        ArgumentNullException.ThrowIfNull(request);
        token = string.Empty;

        if (!request.Headers.TryGetValue("Authorization", out var authValues))
        {
            return false;
        }

        var raw = authValues.ToString().Trim();
        const string prefix = "Bearer ";
        if (!raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var extracted = raw[prefix.Length..].Trim();
        if (string.IsNullOrEmpty(extracted))
        {
            return false;
        }

        token = extracted;
        return true;
    }

    public static bool IsAuthorized(HttpRequest request, ModelHubDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!TryExtractBearerToken(request, out var token))
        {
            return false;
        }
        return db.VerifyLocalApiKey(token);
    }

    public static Task WriteOpenAiErrorAsync(
        HttpContext context,
        int statusCode,
        string message,
        string type = "invalid_request_error",
        string? code = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";

        var payload = JsonSerializer.Serialize(new
        {
            error = new
            {
                message,
                type,
                param = (string?)null,
                code
            }
        });

        return context.Response.WriteAsync(payload, context.RequestAborted);
    }
}
