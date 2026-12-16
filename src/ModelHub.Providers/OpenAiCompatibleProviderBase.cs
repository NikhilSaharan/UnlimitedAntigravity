using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ModelHub.Core;

namespace ModelHub.Providers;

/// <summary>
/// Base class for OpenAI-compatible LLM provider adapters.
/// Enforces no auto-redirect, HTTPS-only compile-time URLs, and typed error mapping.
/// </summary>
public abstract class OpenAiCompatibleProviderBase : ILlmProvider, IDisposable
{
    private readonly HttpClient _httpClient;

    protected OpenAiCompatibleProviderBase(HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        SocketsHttpHandler? ownedHandler = null;
        HttpClient? httpClient = null;
        try
        {
            if (handler is null)
            {
                ownedHandler = new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    ConnectTimeout = TimeSpan.FromSeconds(15)
                };
                httpClient = new HttpClient(ownedHandler, disposeHandler: true);
                ownedHandler = null;
            }
            else
            {
                httpClient = new HttpClient(handler, disposeHandler: false);
            }

            httpClient.Timeout = timeout ?? TimeSpan.FromSeconds(60);
            _httpClient = httpClient;
            httpClient = null;
        }
        finally
        {
            ownedHandler?.Dispose();
            httpClient?.Dispose();
        }
    }

    public abstract ProviderDescriptor Descriptor { get; }

    /// <summary>
    /// Returns the base URL as a Uri for proper URI operations.
    /// </summary>
    protected virtual Uri ResolveBaseUrl(Credential c)
    {
        ArgumentNullException.ThrowIfNull(c);
        return new Uri(Descriptor.BaseUrl.TrimEnd('/'));
    }

    protected virtual void ApplyAuthHeaders(HttpRequestMessage req, Credential c)
    {
        ArgumentNullException.ThrowIfNull(c);
        ArgumentNullException.ThrowIfNull(req);
        var apiKey = c.ResolveApiKey();
        if (!string.IsNullOrEmpty(apiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
    }

    protected virtual void ApplyCustomHeaders(HttpRequestMessage req, Credential c)
    {
        ArgumentNullException.ThrowIfNull(c);
        ArgumentNullException.ThrowIfNull(req);
    }

    public virtual Task<KeyCheckResult> ValidateKeyAsync(Credential c, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        return ExecuteKeyCheckAsync(async () =>
        {
            var url = $"{ResolveBaseUrl(c)}/models";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyAuthHeaders(req, c);
            ApplyCustomHeaders(req, c);
            return await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        }, ct);
    }

    /// <summary>
    /// Executes a key validation HTTP probe and maps response status and network/timeout errors
    /// into a typed <see cref="KeyCheckResult"/>.
    /// </summary>
    protected async Task<KeyCheckResult> ExecuteKeyCheckAsync(
        Func<Task<HttpResponseMessage>> sendProbeAsync,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sendProbeAsync);
        try
        {
            using var resp = await sendProbeAsync().ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var status = UpstreamErrorMapper.ClassifyKeyStatus(resp.StatusCode, body);

            return new KeyCheckResult
            {
                Status = status,
                StatusCode = (int)resp.StatusCode,
                ErrorMessage = status == KeyStatus.Valid ? null : UpstreamErrorMapper.ExtractErrorMessage(body, resp.StatusCode),
                Descriptor = Descriptor
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException ex)
        {
            return new KeyCheckResult
            {
                Status = KeyStatus.Unknown,
                ErrorMessage = UpstreamErrorMapper.Redact(ex.Message),
                Descriptor = Descriptor
            };
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new KeyCheckResult
            {
                Status = KeyStatus.Invalid,
                StatusCode = (int)ex.StatusCode.Value,
                ErrorMessage = UpstreamErrorMapper.Redact(ex.Message),
                Descriptor = Descriptor
            };
        }
        catch (HttpRequestException ex)
        {
            return new KeyCheckResult
            {
                Status = KeyStatus.Unknown,
                StatusCode = ex.StatusCode.HasValue ? (int)ex.StatusCode.Value : null,
                ErrorMessage = UpstreamErrorMapper.Redact(ex.Message),
                Descriptor = Descriptor
            };
        }
        catch (InvalidOperationException ex)
        {
            return new KeyCheckResult
            {
                Status = KeyStatus.Unknown,
                ErrorMessage = UpstreamErrorMapper.Redact(ex.Message),
                Descriptor = Descriptor
            };
        }
    }

    public virtual async Task<IReadOnlyList<ModelInfo>> ListModelsAsync(Credential c, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        var url = $"{ResolveBaseUrl(c)}/models";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuthHeaders(req, c);
        ApplyCustomHeaders(req, c);

        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            throw new ProviderHttpException(
                (int)resp.StatusCode,
                UpstreamErrorMapper.ClassifyHttpError((int)resp.StatusCode, body, resp.Headers),
                UpstreamErrorMapper.ExtractErrorMessage(body, resp.StatusCode));
        }

        return ParseOpenAiModelsResponse(body);
    }

    public virtual async Task<UpstreamResponse> SendChatAsync(Credential c, ChatRequest r, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        ArgumentNullException.ThrowIfNull(r);

        try
        {
            var url = $"{ResolveBaseUrl(c)}/chat/completions";
            var payload = BuildRequestPayload(r);
            TransformRequestPayload(payload, c, r);

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            ApplyAuthHeaders(req, c);
            ApplyCustomHeaders(req, c);

            var completionOption = r.Stream
                ? HttpCompletionOption.ResponseHeadersRead
                : HttpCompletionOption.ResponseContentRead;

            var resp = await _httpClient.SendAsync(req, completionOption, ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var statusCode = (int)resp.StatusCode;
                var errorType = UpstreamErrorMapper.ClassifyHttpError(statusCode, errBody, resp.Headers);
                var retryAfter = UpstreamErrorMapper.ParseRetryAfterSeconds(resp.Headers);
                var msg = UpstreamErrorMapper.ExtractErrorMessage(errBody, resp.StatusCode);
                resp.Dispose();

                return new UpstreamResponse
                {
                    IsError = true,
                    StatusCode = statusCode,
                    UpstreamError = errorType,
                    ErrorType = errorType.ToString(),
                    ErrorMessage = msg,
                    RetryAfterSeconds = retryAfter,
                    RawResponse = UpstreamErrorMapper.Redact(errBody)
                };
            }

            if (r.Stream)
            {
                var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                return new UpstreamResponse
                {
                    StatusCode = (int)resp.StatusCode,
                    Model = r.Model,
                    ResponseStream = stream,
                    HttpResponse = resp
                };
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = ParseNonStreamingResponse(body, (int)resp.StatusCode, r.Model);
            resp.Dispose();
            return parsed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new UpstreamResponse
            {
                IsError = true,
                UpstreamError = UpstreamErrorType.Cancelled,
                ErrorType = nameof(UpstreamErrorType.Cancelled),
                ErrorMessage = "Request was cancelled by client."
            };
        }
        catch (TaskCanceledException ex)
        {
            return new UpstreamResponse
            {
                IsError = true,
                StatusCode = 408,
                UpstreamError = UpstreamErrorType.TimeoutOrServerError,
                ErrorType = nameof(UpstreamErrorType.TimeoutOrServerError),
                ErrorMessage = UpstreamErrorMapper.Redact(ex.Message)
            };
        }
        catch (HttpRequestException ex)
        {
            return new UpstreamResponse
            {
                IsError = true,
                StatusCode = ex.StatusCode.HasValue ? (int)ex.StatusCode.Value : null,
                UpstreamError = UpstreamErrorType.NetworkError,
                ErrorType = nameof(UpstreamErrorType.NetworkError),
                ErrorMessage = UpstreamErrorMapper.Redact(ex.Message)
            };
        }
    }

    protected virtual JsonObject BuildRequestPayload(ChatRequest r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var json = JsonSerializer.Serialize(r);
        var node = JsonNode.Parse(json)?.AsObject() ?? new JsonObject();

        // Support legacy ChatRequest.Message convenience property when Messages is empty
        if (r.Messages.Count == 0 && !string.IsNullOrEmpty(r.Message))
        {
            node["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = r.Message
                }
            };
        }

        return node;
    }

    protected virtual void TransformRequestPayload(JsonObject payload, Credential c, ChatRequest r)
    {
        StripExtraContentFromToolCalls(payload);
    }

    protected virtual UpstreamResponse ParseNonStreamingResponse(string body, int statusCode, string? requestedModel)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        var id = root.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
        var model = root.TryGetProperty("model", out var modelProp) ? modelProp.GetString() : requestedModel;

        string? content = null;
        string? reasoning = null;
        string? finishReason = null;
        ReadOnlyCollection<ToolCallInfo>? toolCalls = null;

        if (root.TryGetProperty("choices", out var choicesProp) &&
            choicesProp.ValueKind == JsonValueKind.Array &&
            choicesProp.GetArrayLength() > 0)
        {
            var first = choicesProp[0];
            if (first.TryGetProperty("finish_reason", out var frProp) && frProp.ValueKind == JsonValueKind.String)
            {
                finishReason = frProp.GetString();
            }

            if (first.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.Object)
            {
                if (msgProp.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
                {
                    content = contentProp.GetString();
                }

                if (msgProp.TryGetProperty("reasoning_content", out var reasonProp) && reasonProp.ValueKind == JsonValueKind.String)
                {
                    reasoning = reasonProp.GetString();
                }

                if (msgProp.TryGetProperty("tool_calls", out var tcProp) && tcProp.ValueKind == JsonValueKind.Array)
                {
                    toolCalls = ParseToolCalls(tcProp);
                }
            }
        }

        int promptTokens = 0;
        int completionTokens = 0;
        if (root.TryGetProperty("usage", out var usageProp) && usageProp.ValueKind == JsonValueKind.Object)
        {
            if (usageProp.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt32(out var ptVal))
            {
                promptTokens = ptVal;
            }
            if (usageProp.TryGetProperty("completion_tokens", out var ctProp) && ctProp.TryGetInt32(out var ctVal))
            {
                completionTokens = ctVal;
            }
        }

        return new UpstreamResponse
        {
            Id = id,
            Model = model,
            Content = content,
            ReasoningContent = reasoning,
            FinishReason = finishReason,
            StatusCode = statusCode,
            PromptTokens = promptTokens,
            CompletionTokens = completionTokens,
            ToolCalls = toolCalls,
            RawResponse = UpstreamErrorMapper.Redact(body)
        };
    }

    /// <summary>
    /// Parses tool calls from a <see cref="JsonElement"/> array.
    /// Returns a <see cref="ReadOnlyCollection{T}"/> for CA1002 compliance.
    /// </summary>
    protected virtual ReadOnlyCollection<ToolCallInfo> ParseToolCalls(JsonElement toolCallsArray)
    {
        var list = new List<ToolCallInfo>();
        foreach (var item in toolCallsArray.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var idP) ? idP.GetString() ?? string.Empty : string.Empty;
            var type = item.TryGetProperty("type", out var typeP) ? typeP.GetString() ?? "function" : "function";
            var name = string.Empty;
            var args = string.Empty;

            if (item.TryGetProperty("function", out var fnP) && fnP.ValueKind == JsonValueKind.Object)
            {
                name = fnP.TryGetProperty("name", out var nP) ? nP.GetString() ?? string.Empty : string.Empty;
                args = fnP.TryGetProperty("arguments", out var aP) ? aP.GetString() ?? string.Empty : string.Empty;
            }

            string? thoughtSig = null;
            if (item.TryGetProperty("extra_content", out var extraP) &&
                extraP.ValueKind == JsonValueKind.Object &&
                extraP.TryGetProperty("google", out var googleP) &&
                googleP.ValueKind == JsonValueKind.Object &&
                googleP.TryGetProperty("thought_signature", out var sigP) &&
                sigP.ValueKind == JsonValueKind.String)
            {
                thoughtSig = sigP.GetString();
            }

            list.Add(new ToolCallInfo
            {
                Id = id,
                Type = type,
                Name = name,
                Arguments = args,
                ThoughtSignature = thoughtSig
            });
        }
        return new ReadOnlyCollection<ToolCallInfo>(list);
    }

    protected IReadOnlyList<ModelInfo> ParseOpenAiModelsResponse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var list = new List<ModelInfo>();
        if (!doc.RootElement.TryGetProperty("data", out var dataProp) || dataProp.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var item in dataProp.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var modelId = idProp.GetString()!;
            var displayName = item.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                ? nameProp.GetString()!
                : modelId;

            var contextLength = ReadIntProperty(item, "context_length")
                ?? ReadIntProperty(item, "context_window")
                ?? ReadIntProperty(item, "max_context_length")
                ?? (item.TryGetProperty("top_provider", out var tpCtx) && tpCtx.ValueKind == JsonValueKind.Object
                    ? ReadIntProperty(tpCtx, "context_length")
                    : null)
                ?? 0;

            var maxOutput = ReadIntProperty(item, "max_completion_tokens")
                ?? ReadIntProperty(item, "max_output_tokens")
                ?? ReadIntProperty(item, "max_tokens")
                ?? (item.TryGetProperty("top_provider", out var tpProp) && tpProp.ValueKind == JsonValueKind.Object
                    ? ReadIntProperty(tpProp, "max_completion_tokens")
                    : null)
                ?? 0;

            var supportsTools = DetectToolSupport(item);
            var supportsVision = DetectVisionSupport(item);
            var isFree = DetectIsFree(item, modelId);

            list.Add(new ModelInfo
            {
                Provider = Descriptor.Id,
                ModelId = modelId,
                DisplayName = displayName,
                ContextLength = contextLength,
                MaxOutputTokens = maxOutput,
                SupportsTools = supportsTools,
                SupportsVision = supportsVision,
                IsFree = isFree,
                Rank = 50
            });
        }

        return list;
    }

    private static int? ReadIntProperty(JsonElement obj, string name)
    {
        return obj.TryGetProperty(name, out var prop) &&
               prop.ValueKind == JsonValueKind.Number &&
               prop.TryGetInt32(out var val)
            ? val
            : null;
    }

    private static bool DetectToolSupport(JsonElement item)
    {
        if (item.TryGetProperty("supported_parameters", out var spProp) && spProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var param in spProp.EnumerateArray())
            {
                if (param.ValueKind == JsonValueKind.String &&
                    string.Equals(param.GetString(), "tools", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (item.TryGetProperty("supports_tools", out var stProp) &&
            (stProp.ValueKind == JsonValueKind.True || stProp.ValueKind == JsonValueKind.False))
        {
            return stProp.GetBoolean();
        }

        if (item.TryGetProperty("capabilities", out var capProp) && capProp.ValueKind == JsonValueKind.Object)
        {
            if (capProp.TryGetProperty("function_calling", out var fcProp) && fcProp.ValueKind == JsonValueKind.True)
            {
                return true;
            }
            if (capProp.TryGetProperty("tools", out var toolsCap) && toolsCap.ValueKind == JsonValueKind.True)
            {
                return true;
            }
        }

        if (item.TryGetProperty("tags", out var tagsProp) && tagsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var tag in tagsProp.EnumerateArray())
            {
                if (tag.ValueKind == JsonValueKind.String &&
                    string.Equals(tag.GetString(), "tool-use", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool DetectVisionSupport(JsonElement item)
    {
        if (item.TryGetProperty("supports_vision", out var svProp) &&
            (svProp.ValueKind == JsonValueKind.True || svProp.ValueKind == JsonValueKind.False))
        {
            return svProp.GetBoolean();
        }

        if (item.TryGetProperty("capabilities", out var capProp) &&
            capProp.ValueKind == JsonValueKind.Object &&
            capProp.TryGetProperty("vision", out var visCap) &&
            visCap.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (item.TryGetProperty("architecture", out var archProp) && archProp.ValueKind == JsonValueKind.Object)
        {
            if (archProp.TryGetProperty("input_modalities", out var inMod) && ArrayContainsString(inMod, "image"))
            {
                return true;
            }
            if (archProp.TryGetProperty("modality", out var modProp) &&
                modProp.ValueKind == JsonValueKind.String &&
                (modProp.GetString()?.Contains("image", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return true;
            }
        }

        if (item.TryGetProperty("tags", out var tagsProp) && ArrayContainsString(tagsProp, "vision"))
        {
            return true;
        }

        return false;
    }

    private static bool ArrayContainsString(JsonElement array, string target)
    {
        if (array.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var el in array.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.String &&
                string.Equals(el.GetString(), target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool DetectIsFree(JsonElement item, string modelId)
    {
        if (modelId.EndsWith(":free", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (item.TryGetProperty("pricing", out var pricingProp) && pricingProp.ValueKind == JsonValueKind.Object)
        {
            var hasInput = TryReadZeroPrice(pricingProp, "prompt") ?? TryReadZeroPrice(pricingProp, "input");
            var hasOutput = TryReadZeroPrice(pricingProp, "completion") ?? TryReadZeroPrice(pricingProp, "output");
            if (hasInput == true && hasOutput == true)
            {
                return true;
            }
        }

        return false;
    }

    private static bool? TryReadZeroPrice(JsonElement pricingObj, string key)
    {
        if (!pricingObj.TryGetProperty(key, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var decVal))
        {
            return decVal == 0m;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            decimal.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed == 0m;
        }

        return null;
    }

    protected Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage req, CancellationToken ct) =>
        _httpClient.SendAsync(req, ct);

    /// <summary>
    /// Helper to remove reasoning_content from assistant messages in history.
    /// Used by Groq, Cerebras, Mistral.
    /// </summary>
    protected static void StripReasoningContentFromHistory(JsonObject payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        if (payload["messages"] is not JsonArray messages)
        {
            return;
        }

        foreach (var node in messages)
        {
            if (node is JsonObject msg &&
                string.Equals(msg["role"]?.GetValue<string>(), "assistant", StringComparison.OrdinalIgnoreCase))
            {
                msg.Remove("reasoning_content");
            }
        }
    }

    /// <summary>
    /// Removes provider-specific extra_content (such as Google thought_signature metadata)
    /// from assistant tool_calls when forwarding history to non-Google providers.
    /// </summary>
    protected static void StripExtraContentFromToolCalls(JsonObject payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        if (payload["messages"] is not JsonArray messages)
        {
            return;
        }

        foreach (var node in messages)
        {
            if (node is not JsonObject msg || msg["tool_calls"] is not JsonArray toolCalls)
            {
                continue;
            }

            foreach (var tcNode in toolCalls)
            {
                if (tcNode is JsonObject tcObj)
                {
                    tcObj.Remove("extra_content");
                }
            }
        }
    }

    #region IDisposable Support

    private bool _disposed;

    /// <summary>
    /// Finalizes the instance and releases resources.
    /// </summary>
    ~OpenAiCompatibleProviderBase()
    {
        // Finalizer calls Dispose(false) since the object may not be deterministic
        Dispose(false);
    }

    /// <summary>
    /// Disposes the HttpClient and associated resources.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases the unmanaged resources used by the OpenAiCompatibleProviderBase and optionally releases the managed resources.
    /// </summary>
    /// <param name="disposing">true to release both managed and unmanaged resources; false to release only unmanaged resources.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                // Dispose managed resources
                _httpClient?.Dispose();
            }
            // Note: the HttpMessageHandler is owned by the HttpClient, so we don't dispose it separately
            _disposed = true;
        }
    }

    #endregion
}

/// <summary>
/// Exception thrown when a provider HTTP request fails.
/// Provides structured error information including status code and error type.
/// </summary>
public sealed class ProviderHttpException : ProviderException
{
    public ProviderHttpException(int statusCode, UpstreamErrorType errorType, string message)
        : base(statusCode, errorType, message)
    {
    }

    public ProviderHttpException()
    {
    }

    public ProviderHttpException(string message)
        : base(message)
    {
    }

    public ProviderHttpException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}