using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace ModelHub.Core;

/// <summary>
/// Metadata about a provider (name, base URL, quirks).
/// </summary>
public record ProviderDescriptor
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    [SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "May contain URL template placeholders such as {accountId}")]
    public string BaseUrl { get; init; } = string.Empty;

    [SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "External documentation/key-creation URL")]
    public string GetApiKeyUrl { get; init; } = string.Empty;
    public bool RequiresAccountId { get; init; }
    public string? AuthHeaderName { get; init; }
    public IReadOnlyList<string>? RequiredQuirks { get; init; }
}

/// <summary>
/// Credential validation status.
/// </summary>
public enum KeyStatus
{
    Unknown,
    Valid,
    Invalid
}

/// <summary>
/// Credential information for a provider key.
/// </summary>
public record Credential
{
    public string Provider { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "DPAPI encrypted byte blob")]
    public byte[] SecretBlob { get; init; } = Array.Empty<byte>();
    public string? AccountId { get; init; }  // e.g. Cloudflare Account ID
    public string? ApiKeyId { get; init; }

    /// <summary>
    /// Transient plaintext API key for in-memory adapter calls. Never persisted or logged.
    /// </summary>
    [JsonIgnore]
    public string? PlaintextApiKey { get; init; }

    /// <summary>
    /// Resolves the API key string from PlaintextApiKey or UTF-8 SecretBlob.
    /// </summary>
    public string ResolveApiKey() =>
        !string.IsNullOrEmpty(PlaintextApiKey)
            ? PlaintextApiKey
            : Encoding.UTF8.GetString(SecretBlob);
}

/// <summary>
/// Result of key validation.
/// </summary>
public record KeyCheckResult
{
    public bool IsValid => Status == KeyStatus.Valid;
    public KeyStatus Status { get; init; } = KeyStatus.Unknown;
    public string? ErrorMessage { get; init; }
    public int? StatusCode { get; init; }
    public ProviderDescriptor? Descriptor { get; init; }
}

/// <summary>
/// Information about a model offered by a provider.
/// </summary>
public record ModelInfo
{
    public static ModelInfo Empty { get; } = new();

    public string Provider { get; init; } = string.Empty;
    public string ModelId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public int ContextLength { get; init; }
    public int MaxOutputTokens { get; init; }
    public bool SupportsTools { get; init; }
    public bool SupportsVision { get; init; }
    public bool IsFree { get; init; }
    public int Rank { get; init; }  // User-editable intelligence rank (1-100)
}

/// <summary>
/// Typed classification of upstream errors.
/// </summary>
public enum UpstreamErrorType
{
    None,
    BadRequest,
    ModelSpecificBadRequest,
    InvalidKey,
    PaymentRequired,
    ModelNotAllowed,
    ModelUnavailable,
    PayloadTooLarge,
    TimeoutOrServerError,
    RateLimitMinute,
    DailyQuotaExhausted,
    Cancelled,
    NetworkError,
    Unknown
}

/// <summary>
/// Upstream API response from a provider.
/// </summary>
public record UpstreamResponse
{
    public string? Id { get; init; }
    public string? Model { get; init; }
    public string? Content { get; init; }
    public string? ReasoningContent { get; init; }
    public string? FinishReason { get; init; }
    public bool IsError { get; init; }
    public UpstreamErrorType UpstreamError { get; init; } = UpstreamErrorType.None;
    public string? ErrorType { get; init; }
    public string? ErrorMessage { get; init; }
    public int? StatusCode { get; init; }
    public int? RetryAfterSeconds { get; init; }
    public int PromptTokens { get; init; }
    public int CompletionTokens { get; init; }
    public IReadOnlyList<ToolCallInfo>? ToolCalls { get; init; }
    public string? RawResponse { get; init; }  // Redacted before logging
    public Stream? ResponseStream { get; init; }
    public HttpResponseMessage? HttpResponse { get; init; }
}

/// <summary>
/// Represents a tool call returned by an upstream model.
/// </summary>
public record ToolCallInfo
{
    public string Id { get; init; } = string.Empty;
    public string Type { get; init; } = "function";
    public string Name { get; init; } = string.Empty;
    public string Arguments { get; init; } = string.Empty;
    public string? ThoughtSignature { get; init; }
}

/// <summary>
/// Interface for all AI provider adapters.
/// </summary>
public interface ILlmProvider
{
    /// <summary>
    /// Unique identifier for this provider (matches ProviderDescriptor.Id).
    /// </summary>
    ProviderDescriptor Descriptor { get; }

    /// <summary>
    /// Validate that the credential works with the provider.
    /// </summary>
    Task<KeyCheckResult> ValidateKeyAsync(Credential c, CancellationToken ct);

    /// <summary>
    /// List available models for this provider/key combination.
    /// </summary>
    Task<IReadOnlyList<ModelInfo>> ListModelsAsync(Credential c, CancellationToken ct);

    /// <summary>
    /// Send a chat completion request to the provider.
    /// </summary>
    Task<UpstreamResponse> SendChatAsync(Credential c, ChatRequest r, CancellationToken ct);
}

/// <summary>
/// OpenAI-compatible chat message. Preserves unknown JSON fields.
/// </summary>
public record ChatMessage
{
    [JsonPropertyName("role")]
    public string Role { get; init; } = string.Empty;

    [JsonPropertyName("content")]
    public JsonElement? Content { get; init; }

    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }

    [JsonPropertyName("tool_calls")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<JsonElement>? ToolCalls { get; init; }

    [JsonPropertyName("tool_call_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolCallId { get; init; }

    [JsonPropertyName("reasoning_content")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasoningContent { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; init; }
}

/// <summary>
/// Chat request sent to providers. Keeps unknown JSON fields so new parameters
/// are not silently lost.
/// </summary>
public record ChatRequest
{
    [JsonPropertyName("model")]
    public string? Model { get; init; }

    [JsonPropertyName("messages")]
    public IReadOnlyList<ChatMessage> Messages { get; init; } = Array.Empty<ChatMessage>();

    [JsonPropertyName("stream")]
    public bool Stream { get; init; }

    [JsonPropertyName("max_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxTokens { get; init; }

    [JsonPropertyName("temperature")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Temperature { get; init; }

    [JsonPropertyName("tools")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<JsonElement>? Tools { get; init; }

    [JsonPropertyName("tool_choice")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ToolChoice { get; init; }

    [JsonPropertyName("parallel_tool_calls")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ParallelToolCalls { get; init; }

    [JsonPropertyName("stream_options")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? StreamOptions { get; init; }

    /// <summary>
    /// Legacy convenience property for simple single-message tests.
    /// </summary>
    [JsonIgnore]
    public string? Message { get; init; }

    [JsonIgnore]
    public IReadOnlyDictionary<string, object>? Metadata { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; init; }
}

/// <summary>
/// Exception thrown by provider adapters when an upstream HTTP request fails.
/// </summary>
public class ProviderException : Exception
{
    public int StatusCode { get; }
    public UpstreamErrorType ErrorType { get; }

    public ProviderException()
        : base(string.Empty)
    {
        StatusCode = 0;
        ErrorType = UpstreamErrorType.Unknown;
    }

    public ProviderException(string message)
        : base(message)
    {
        StatusCode = 0;
        ErrorType = UpstreamErrorType.Unknown;
    }

    public ProviderException(string message, Exception innerException)
        : base(message, innerException)
    {
        StatusCode = 0;
        ErrorType = UpstreamErrorType.Unknown;
    }

    public ProviderException(int statusCode, UpstreamErrorType errorType, string message)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorType = errorType;
    }
}
