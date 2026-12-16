using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace ModelHub.Providers;

/// <summary>
/// Represents a single parsed Server-Sent Events (SSE) frame.
/// </summary>
public sealed record SseEvent
{
    public string? EventType { get; init; }
    public string Data { get; init; } = string.Empty;
    public bool IsDone { get; init; }
    public bool IsComment { get; init; }
    public bool IsError { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ErrorCode { get; init; }
    public JsonDocument? Json { get; init; }
}

/// <summary>
/// Streaming SSE parser that handles split chunks, comments, [DONE],
/// multi-line data fields, and mid-stream error objects.
/// </summary>
public static class SseParser
{
    /// <summary>
    /// Reads SSE events from a stream asynchronously.
    /// </summary>
    public static async IAsyncEnumerable<SseEvent> ParseAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);

        string? currentEvent = null;
        var dataBuffer = new StringBuilder();
        var hasData = false;

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                // End of stream: flush any buffered event
                if (hasData)
                {
                    var evt = BuildEvent(currentEvent, dataBuffer.ToString());
                    yield return evt;
                }
                yield break;
            }

            // Blank line dispatches the accumulated event
            if (line.Length == 0)
            {
                if (hasData)
                {
                    var evt = BuildEvent(currentEvent, dataBuffer.ToString());
                    currentEvent = null;
                    dataBuffer.Clear();
                    hasData = false;
                    yield return evt;

                    if (evt.IsDone)
                    {
                        yield break;
                    }
                }
                else
                {
                    currentEvent = null;
                }
                continue;
            }

            // SSE comment line (e.g., ": keep-alive" or ": OPENROUTER PROCESSING")
            if (line.StartsWith(':'))
            {
                yield return new SseEvent
                {
                    IsComment = true,
                    Data = line.Length > 1 ? line[1..].TrimStart() : string.Empty
                };
                continue;
            }

            var colonIndex = line.IndexOf(':', StringComparison.Ordinal);
            string field;
            string value;
            if (colonIndex >= 0)
            {
                field = line[..colonIndex];
                value = line[(colonIndex + 1)..];
                if (value.StartsWith(' '))
                {
                    value = value[1..];
                }
            }
            else
            {
                field = line;
                value = string.Empty;
            }

            switch (field)
            {
                case "event":
                    currentEvent = value;
                    break;
                case "data":
                    if (hasData)
                    {
                        dataBuffer.Append('\n');
                    }
                    dataBuffer.Append(value);
                    hasData = true;
                    break;
            }
        }
    }

    private static SseEvent BuildEvent(string? eventType, string data)
    {
        var trimmed = data.Trim();
        if (string.Equals(trimmed, "[DONE]", StringComparison.Ordinal))
        {
            return new SseEvent
            {
                EventType = eventType,
                Data = trimmed,
                IsDone = true
            };
        }

        JsonDocument? doc = null;
        var isError = string.Equals(eventType, "error", StringComparison.OrdinalIgnoreCase);
        string? errorMessage = null;
        string? errorCode = null;

        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("error", out var errorProp))
                {
                    isError = true;
                    if (errorProp.ValueKind == JsonValueKind.Object)
                    {
                        if (errorProp.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String)
                        {
                            errorMessage = msgProp.GetString();
                        }
                        if (errorProp.TryGetProperty("code", out var codeProp))
                        {
                            errorCode = codeProp.ValueKind == JsonValueKind.String
                                ? codeProp.GetString()
                                : codeProp.ToString();
                        }
                    }
                    else if (errorProp.ValueKind == JsonValueKind.String)
                    {
                        errorMessage = errorProp.GetString();
                    }
                }
            }
            catch (JsonException)
            {
                // Leave doc null; caller can inspect raw Data
            }
        }

        return new SseEvent
        {
            EventType = eventType,
            Data = trimmed,
            IsError = isError,
            ErrorMessage = errorMessage,
            ErrorCode = errorCode,
            Json = doc
        };
    }
}
