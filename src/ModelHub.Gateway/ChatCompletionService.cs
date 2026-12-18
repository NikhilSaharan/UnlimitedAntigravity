using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using ModelHub.Core;
using ModelHub.Infrastructure;
using ModelHub.Providers;
using Serilog;

namespace ModelHub.Gateway;

/// <summary>
/// Handles OpenAI-compatible /v1/chat/completions routing, pre-TTFB failover,
/// SSE streaming passthrough, and metadata-only request logging.
/// </summary>
public sealed class ChatCompletionService : IDisposable, IAsyncDisposable
{
    public static readonly IReadOnlyList<string> VirtualRouterIds =
    [
        "auto",
        "auto:balanced",
        "auto:smart",
        "auto:fast",
        "auto:reliable"
    ];

    private const int MaxFailoverAttempts = 8;
    private const int PreTtfbAttemptTimeoutMs = 15_000;
    private const int MidStreamIdleTimeoutMs = 45_000;
    private const int TotalFailoverBudgetMs = 60_000;

    private readonly ModelHubDbContext _db;
    private readonly Dictionary<string, ILlmProvider> _providers;
    private readonly IModelDiscoveryService? _discovery;
    private readonly StickySessionManager _stickySessions;
    private readonly ThoughtSignatureCache? _thoughtSignatures;
    private readonly ConcurrentDictionary<string, ModelMetrics> _metrics = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _inFlightRefreshes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Task, byte> _backgroundTasks = new();
    private readonly SemaphoreSlim _refreshGate = new(2, 2);
    private readonly CancellationTokenSource _shutdownCts = new();
    private int _disposed;

    public ChatCompletionService(
        ModelHubDbContext db,
        IEnumerable<ILlmProvider> providers,
        IModelDiscoveryService? discovery = null,
        StickySessionManager? stickySessions = null,
        ThoughtSignatureCache? thoughtSignatures = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(providers);

        _db = db;
        _discovery = discovery;
        _stickySessions = stickySessions ?? new StickySessionManager();
        _providers = new Dictionary<string, ILlmProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in providers)
        {
            _providers[p.Descriptor.Id] = p;
        }
        _thoughtSignatures = thoughtSignatures
            ?? _providers.Values.OfType<GoogleAiStudioProvider>().FirstOrDefault()?.ThoughtSignatures;
    }

    public static bool IsVirtualModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        foreach (var v in VirtualRouterIds)
        {
            if (string.Equals(v, modelId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public async Task ExecuteAsync(HttpContext context, ChatRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);

        var requestedModel = string.IsNullOrWhiteSpace(request.Model) ? "auto" : request.Model.Trim();
        var isCompaction = IsCompactionRequest(request);
        var effectiveModel = isCompaction ? "auto:fast" : requestedModel;
        var sessionId = context.Request.Headers["X-Session-Id"].ToString();
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            sessionId = null;
        }

        var candidates = ResolveCandidates(request, effectiveModel, sessionId);
        if (candidates.Count == 0 && isCompaction)
        {
            candidates = ResolveCandidates(request, requestedModel, sessionId);
        }

        if (candidates.Count == 0)
        {
            await LoopbackSecurityMiddleware.WriteOpenAiErrorAsync(
                context,
                StatusCodes.Status503ServiceUnavailable,
                $"No available models found for '{requestedModel}'. Add a valid API key or enable a compatible model.",
                type: "model_unavailable",
                code: "model_unavailable").ConfigureAwait(false);
            return;
        }

        var sw = Stopwatch.StartNew();
        UpstreamResponse? lastError = null;
        string? lastFailoverReason = null;
        var attempts = 0;
        var maxAttempts = Math.Min(candidates.Count, MaxFailoverAttempts);

        for (int i = 0; i < maxAttempts; i++)
        {
            if (i > 0 && sw.ElapsedMilliseconds >= TotalFailoverBudgetMs)
            {
                break;
            }

            var candidate = candidates[i];
            attempts++;

            var secretBytes = _db.TryGetDecryptedSecret(candidate.Credential.Id);
            if (secretBytes is null || secretBytes.Length == 0)
            {
                lastFailoverReason = "credential_decrypt_failed";
                continue;
            }

            var transientCred = new Credential
            {
                Provider = candidate.Provider.Descriptor.Id,
                Label = candidate.Credential.Label,
                PlaintextApiKey = Encoding.UTF8.GetString(secretBytes),
                AccountId = candidate.Credential.AccountId
            };

            var upstreamRequest = request with { Model = candidate.Model.ModelId };
            var attemptStartMs = sw.ElapsedMilliseconds;
            UpstreamResponse response;
            using (var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                attemptCts.CancelAfter(PreTtfbAttemptTimeoutMs);
                try
                {
                    response = await candidate.Provider.SendChatAsync(transientCred, upstreamRequest, attemptCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && attemptCts.IsCancellationRequested)
                {
                    response = new UpstreamResponse
                    {
                        IsError = true,
                        StatusCode = StatusCodes.Status408RequestTimeout,
                        UpstreamError = UpstreamErrorType.TimeoutOrServerError,
                        ErrorType = nameof(UpstreamErrorType.TimeoutOrServerError),
                        ErrorMessage = $"Upstream timed out after {PreTtfbAttemptTimeoutMs / 1000}s waiting for response."
                    };
                }

                if (response.IsError &&
                    response.UpstreamError == UpstreamErrorType.Cancelled &&
                    !ct.IsCancellationRequested &&
                    attemptCts.IsCancellationRequested)
                {
                    response = new UpstreamResponse
                    {
                        IsError = true,
                        StatusCode = StatusCodes.Status408RequestTimeout,
                        UpstreamError = UpstreamErrorType.TimeoutOrServerError,
                        ErrorType = nameof(UpstreamErrorType.TimeoutOrServerError),
                        ErrorMessage = $"Upstream timed out after {PreTtfbAttemptTimeoutMs / 1000}s waiting for response."
                    };
                }
            }

            if (!response.IsError)
            {
                if (request.Stream)
                {
                    var streamResult = await TryStreamResponseAsync(
                        context,
                        request,
                        response,
                        candidate,
                        requestedModel,
                        sw,
                        attemptStartMs,
                        attempts,
                        lastFailoverReason,
                        ct).ConfigureAwait(false);

                    if (streamResult.StartedClientStream)
                    {
                        _db.ClearCooldown(candidate.Credential.Id, candidate.Model.ModelId);
                        if (IsVirtualModel(requestedModel))
                        {
                            _stickySessions.Record(
                                request,
                                new StickyBinding(candidate.Provider.Descriptor.Id, candidate.Model.ModelId, candidate.Credential.Id),
                                streamResult.CollectedToolCalls,
                                sessionId);
                        }
                        return;
                    }

                    // Pre-TTFB streaming failure: apply failover and try next candidate
                    lastError = streamResult.PreTtfbError;
                    lastFailoverReason = streamResult.FailoverReason ?? "stream_pre_ttfb_error";
                    if (lastError is not null)
                    {
                        ApplyFailoverState(candidate, lastError);
                    }
                    continue;
                }

                // Non-streaming success: rescue tool calls, extract <think>, and repair arguments JSON
                var processedResponse = ToolRescueEngine.ProcessResponse(request, response);
                if (processedResponse.ToolCalls is { Count: > 0 } && _thoughtSignatures is not null)
                {
                    foreach (var tc in processedResponse.ToolCalls)
                    {
                        if (!string.IsNullOrEmpty(tc.ThoughtSignature))
                        {
                            _thoughtSignatures.Set(tc.Id, tc.Name, tc.Arguments, tc.ThoughtSignature);
                        }
                    }
                }

                var latencyMs = (int)sw.ElapsedMilliseconds;
                RecordSuccessMetrics(candidate.Provider.Descriptor.Id, candidate.Model.ModelId, latencyMs);
                _db.ClearCooldown(candidate.Credential.Id, candidate.Model.ModelId);
                if (IsVirtualModel(requestedModel))
                {
                    _stickySessions.Record(
                        request,
                        new StickyBinding(candidate.Provider.Descriptor.Id, candidate.Model.ModelId, candidate.Credential.Id),
                        processedResponse.ToolCalls,
                        sessionId);
                }

                _db.LogRequest(new RequestLogEntry
                {
                    Id = Guid.NewGuid().ToString(),
                    Timestamp = DateTime.UtcNow,
                    Provider = candidate.Provider.Descriptor.Id,
                    Model = candidate.Model.ModelId,
                    StatusCode = processedResponse.StatusCode ?? 200,
                    LatencyMs = latencyMs,
                    TtfbMs = latencyMs,
                    PromptTokens = processedResponse.PromptTokens,
                    CompletionTokens = processedResponse.CompletionTokens,
                    Attempts = attempts,
                    FailoverReason = lastFailoverReason
                });

                await WriteNonStreamingCompletionAsync(context, processedResponse, requestedModel, candidate.Model.ModelId, ct)
                    .ConfigureAwait(false);
                return;
            }

            // Error before sending anything to client
            lastError = response;
            var decision = ApplyFailoverState(candidate, response);
            lastFailoverReason = $"{response.StatusCode ?? 0}:{decision.Reason}";

            if (!decision.ShouldRetry)
            {
                // On virtual auto* routes, a single provider/model 400 (e.g. unsupported tool/param)
                // should still fail over to other providers/models instead of aborting on Attempt 1.
                if (IsVirtualModel(requestedModel) &&
                    i + 1 < maxAttempts &&
                    response.StatusCode == StatusCodes.Status400BadRequest)
                {
                    _db.SetCooldown(candidate.Credential.Id, candidate.Model.ModelId, 60, "bad_request_virtual_failover");
                    continue;
                }
                break;
            }
        }

        // All candidates exhausted or non-retriable 400 error
        var finalStatus = lastError?.StatusCode is >= 400 and < 600
            ? lastError.StatusCode.Value
            : StatusCodes.Status502BadGateway;
        var finalMessage = lastError?.ErrorMessage ?? "All upstream providers failed to complete the request.";

        _db.LogRequest(new RequestLogEntry
        {
            Id = Guid.NewGuid().ToString(),
            Timestamp = DateTime.UtcNow,
            Provider = candidates[Math.Max(0, attempts - 1)].Provider.Descriptor.Id,
            Model = candidates[Math.Max(0, attempts - 1)].Model.ModelId,
            StatusCode = finalStatus,
            LatencyMs = (int)sw.ElapsedMilliseconds,
            TtfbMs = 0,
            Attempts = attempts,
            FailoverReason = lastFailoverReason
        });

        await LoopbackSecurityMiddleware.WriteOpenAiErrorAsync(
            context,
            finalStatus,
            finalMessage,
            type: finalStatus == 400 ? "invalid_request_error" : "upstream_error",
            code: lastError?.UpstreamError.ToString()).ConfigureAwait(false);
    }

    private List<CandidateRoute> ResolveCandidates(ChatRequest request, string requestedModel, string? sessionId)
    {
        var requiresTools = request.Tools is { Count: > 0 };
        var requiresVision = ContainsVisionContent(request);
        var minContext = EstimateMinContextTokens(request);

        var isVirtual = IsVirtualModel(requestedModel);
        string? pinnedProvider = null;
        var pinnedModelId = requestedModel;

        if (!isVirtual)
        {
            var slashIdx = requestedModel.IndexOf('/', StringComparison.Ordinal);
            if (slashIdx > 0)
            {
                var prefix = requestedModel[..slashIdx];
                if (_providers.ContainsKey(prefix))
                {
                    pinnedProvider = prefix;
                    pinnedModelId = requestedModel[(slashIdx + 1)..];
                }
            }
        }

        var dbModels = _db.GetAvailableModels(
            requiresTools: isVirtual && requiresTools ? true : null,
            onlyFree: null,
            provider: pinnedProvider);

        var credentialsByProvider = _db.GetCredentials()
            .Where(c => c.Enabled && !string.Equals(c.Status, KeyStatus.Invalid.ToString(), StringComparison.OrdinalIgnoreCase))
            .GroupBy(c => c.Provider, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(c => string.Equals(c.Status, KeyStatus.Valid.ToString(), StringComparison.OrdinalIgnoreCase)).ToList(),
                StringComparer.OrdinalIgnoreCase);

        var routes = new List<(CandidateRoute Route, double Score)>();

        foreach (var modelRec in dbModels)
        {
            if (!isVirtual &&
                !string.Equals(modelRec.ModelId, pinnedModelId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals($"{modelRec.Provider}/{modelRec.ModelId}", requestedModel, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(modelRec.DisplayName, requestedModel, StringComparison.OrdinalIgnoreCase) &&
                !(!requestedModel.Contains('/', StringComparison.Ordinal) &&
                  modelRec.ModelId.EndsWith($"/{requestedModel}", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (!_providers.TryGetValue(modelRec.Provider, out var provider))
            {
                continue;
            }

            if (!credentialsByProvider.TryGetValue(modelRec.Provider, out var creds))
            {
                continue;
            }

            var modelInfo = new ModelInfo
            {
                Provider = modelRec.Provider,
                ModelId = modelRec.ModelId,
                DisplayName = modelRec.DisplayName,
                ContextLength = modelRec.ContextLength,
                MaxOutputTokens = modelRec.MaxOutput,
                SupportsTools = modelRec.SupportsTools,
                SupportsVision = modelRec.SupportsVision,
                IsFree = modelRec.IsFree,
                Rank = modelRec.Rank
            };

            foreach (var cred in creds)
            {
                var notCooling = !_db.IsOnCooldown(cred.Id, modelRec.ModelId);
                if (isVirtual)
                {
                    if (!SmartRouter.IsModelAvailable(
                            modelInfo,
                            isKeyValid: true,
                            isModelEnabled: modelRec.Enabled,
                            isNotCooling: notCooling,
                            requiresTools: requiresTools,
                            requiresVision: requiresVision,
                            minContextLength: minContext))
                    {
                        continue;
                    }
                }
                else if (!notCooling)
                {
                    continue;
                }

                var (reliability, speed) = GetMetrics(modelRec.Provider, modelRec.ModelId);
                var score = isVirtual
                    ? SmartRouter.ScoreModel(reliability, speed, modelRec.Rank, requestedModel)
                    : modelRec.Rank / 100.0;

                routes.Add((new CandidateRoute(modelRec, cred, provider), score));
            }
        }

        var ordered = routes
            .OrderByDescending(r => r.Score)
            .Select(r => r.Route)
            .ToList();

        if (isVirtual && ordered.Count > 1)
        {
            var sticky = _stickySessions.TryResolve(request, sessionId);
            if (HasRepeatedToolLoop(request))
            {
                if (sticky is not null)
                {
                    _db.SetCooldown(sticky.CredentialId, sticky.ModelId, 120, "repeated_tool_loop");
                    var idx = ordered.FindIndex(c =>
                        string.Equals(c.Provider.Descriptor.Id, sticky.Provider, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(c.Model.ModelId, sticky.ModelId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(c.Credential.Id, sticky.CredentialId, StringComparison.Ordinal));
                    if (idx >= 0)
                    {
                        var stuck = ordered[idx];
                        ordered.RemoveAt(idx);
                        ordered.Add(stuck);
                    }
                }
            }
            else if (sticky is not null)
            {
                var idx = ordered.FindIndex(c =>
                    string.Equals(c.Provider.Descriptor.Id, sticky.Provider, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(c.Model.ModelId, sticky.ModelId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(c.Credential.Id, sticky.CredentialId, StringComparison.Ordinal));
                if (idx > 0)
                {
                    var match = ordered[idx];
                    ordered.RemoveAt(idx);
                    ordered.Insert(0, match);
                }
            }
        }

        return ordered;
    }

    private FailoverDecision ApplyFailoverState(CandidateRoute candidate, UpstreamResponse error)
    {
        var priorStrikes = _db.GetCooldownStrikes(candidate.Credential.Id, candidate.Model.ModelId);
        var decision = FailoverPolicy.Evaluate(error, priorStrikes);

        if (decision.Action != FailoverAction.ReturnToClient)
        {
            RecordFailureMetrics(candidate.Provider.Descriptor.Id, candidate.Model.ModelId);
        }

        switch (decision.Action)
        {
            case FailoverAction.ReturnToClient:
                return decision;

            case FailoverAction.MarkKeyInvalid:
                _db.UpdateCredentialStatus(candidate.Credential.Id, KeyStatus.Invalid.ToString());
                return decision;

            case FailoverAction.MarkModelUnavailable:
                _db.MarkModelUnavailable(candidate.Provider.Descriptor.Id, candidate.Model.ModelId);
                ScheduleBackgroundProviderRefresh(candidate.Provider.Descriptor.Id);
                return decision;

            default:
                if (decision.CooldownSeconds > 0)
                {
                    if (decision.Scope == CooldownScope.WholeCredential)
                    {
                        _db.SetCredentialCooldown(candidate.Credential.Id, decision.CooldownSeconds, decision.Reason);
                    }
                    else
                    {
                        _db.SetCooldown(candidate.Credential.Id, candidate.Model.ModelId, decision.CooldownSeconds, decision.Reason);
                    }
                }
                return decision;
        }
    }

    private async Task<StreamDispatchResult> TryStreamResponseAsync(
        HttpContext context,
        ChatRequest request,
        UpstreamResponse upstream,
        CandidateRoute candidate,
        string requestedModel,
        Stopwatch totalSw,
        long attemptStartMs,
        int attempts,
        string? priorFailoverReason,
        CancellationToken ct)
    {
        var started = false;
        var ttfbMs = 0;
        var responseModel = IsVirtualModel(requestedModel) ? candidate.Model.ModelId : requestedModel;
        var transformer = new StreamingResponseTransformer(request, responseModel, _thoughtSignatures);

        using var preTtfbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        preTtfbCts.CancelAfter(PreTtfbAttemptTimeoutMs);

        try
        {
            using var httpResp = upstream.HttpResponse;
            using var respStream = upstream.ResponseStream;
            if (respStream is null)
            {
                return new StreamDispatchResult(
                    StartedClientStream: false,
                    PreTtfbError: new UpstreamResponse
                    {
                        IsError = true,
                        StatusCode = 502,
                        UpstreamError = UpstreamErrorType.TimeoutOrServerError,
                        ErrorMessage = "Upstream provider returned empty response stream."
                    },
                    FailoverReason: "empty_stream");
            }

            await foreach (var evt in SseParser.ParseAsync(respStream, preTtfbCts.Token).ConfigureAwait(false))
            {
                if (started)
                {
                    preTtfbCts.CancelAfter(MidStreamIdleTimeoutMs);
                }

                if (evt.IsComment)
                {
                    continue;
                }

                if (evt.IsError)
                {
                    var errMsg = UpstreamErrorMapper.Redact(evt.ErrorMessage ?? "Upstream streaming error.");
                    if (!started)
                    {
                        return new StreamDispatchResult(
                            StartedClientStream: false,
                            PreTtfbError: new UpstreamResponse
                            {
                                IsError = true,
                                StatusCode = 502,
                                UpstreamError = UpstreamErrorType.TimeoutOrServerError,
                                ErrorMessage = errMsg
                            },
                            FailoverReason: "stream_pre_ttfb_error_event");
                    }

                    // Post-TTFB error: emit error frame and close stream cleanly (NO failover)
                    var errFrame = JsonSerializer.Serialize(new
                    {
                        error = new
                        {
                            message = errMsg,
                            type = "upstream_error",
                            code = evt.ErrorCode
                        }
                    });
                    await WriteSseFrameAsync(context.Response, errFrame, ct).ConfigureAwait(false);
                    await WriteSseFrameAsync(context.Response, "[DONE]", ct).ConfigureAwait(false);

                    _db.LogRequest(new RequestLogEntry
                    {
                        Id = Guid.NewGuid().ToString(),
                        Timestamp = DateTime.UtcNow,
                        Provider = candidate.Provider.Descriptor.Id,
                        Model = candidate.Model.ModelId,
                        StatusCode = 200,
                        LatencyMs = (int)totalSw.ElapsedMilliseconds,
                        TtfbMs = ttfbMs,
                        Attempts = attempts,
                        FailoverReason = "post_ttfb_stream_error"
                    });

                    return new StreamDispatchResult(true, null, null, transformer.GetCollectedToolCalls());
                }

                if (evt.IsDone)
                {
                    var trailing = transformer.FlushRemaining();
                    if (!started && trailing.Count == 0)
                    {
                        return new StreamDispatchResult(
                            StartedClientStream: false,
                            PreTtfbError: new UpstreamResponse
                            {
                                IsError = true,
                                StatusCode = 502,
                                UpstreamError = UpstreamErrorType.TimeoutOrServerError,
                                ErrorMessage = "Upstream stream ended without emitting tokens."
                            },
                            FailoverReason: "empty_done_stream");
                    }

                    foreach (var frame in trailing)
                    {
                        EnsureStreamStarted(context, totalSw, attemptStartMs, ref started, ref ttfbMs);
                        await WriteSseFrameAsync(context.Response, frame, ct).ConfigureAwait(false);
                    }

                    await WriteSseFrameAsync(context.Response, "[DONE]", ct).ConfigureAwait(false);
                    var totalLatency = (int)totalSw.ElapsedMilliseconds;
                    RecordSuccessMetrics(candidate.Provider.Descriptor.Id, candidate.Model.ModelId, totalLatency);

                    _db.LogRequest(new RequestLogEntry
                    {
                        Id = Guid.NewGuid().ToString(),
                        Timestamp = DateTime.UtcNow,
                        Provider = candidate.Provider.Descriptor.Id,
                        Model = candidate.Model.ModelId,
                        StatusCode = 200,
                        LatencyMs = totalLatency,
                        TtfbMs = ttfbMs,
                        Attempts = attempts,
                        FailoverReason = priorFailoverReason
                    });

                    return new StreamDispatchResult(true, null, null, transformer.GetCollectedToolCalls());
                }

                var outFrames = transformer.ProcessJsonFrame(evt.Data);
                foreach (var frame in outFrames)
                {
                    if (!started)
                    {
                        preTtfbCts.CancelAfter(MidStreamIdleTimeoutMs);
                    }
                    EnsureStreamStarted(context, totalSw, attemptStartMs, ref started, ref ttfbMs);
                    await WriteSseFrameAsync(context.Response, frame, ct).ConfigureAwait(false);
                }
                evt.Json?.Dispose();
            }

            var remaining = transformer.FlushRemaining();
            if (!started && remaining.Count == 0)
            {
                return new StreamDispatchResult(
                    StartedClientStream: false,
                    PreTtfbError: new UpstreamResponse
                    {
                        IsError = true,
                        StatusCode = 502,
                        UpstreamError = UpstreamErrorType.TimeoutOrServerError,
                        ErrorMessage = "Upstream stream closed before first byte."
                    },
                    FailoverReason: "stream_eof_before_ttfb");
            }

            foreach (var frame in remaining)
            {
                EnsureStreamStarted(context, totalSw, attemptStartMs, ref started, ref ttfbMs);
                await WriteSseFrameAsync(context.Response, frame, ct).ConfigureAwait(false);
            }

            await WriteSseFrameAsync(context.Response, "[DONE]", ct).ConfigureAwait(false);
            var latency = (int)totalSw.ElapsedMilliseconds;
            RecordSuccessMetrics(candidate.Provider.Descriptor.Id, candidate.Model.ModelId, latency);

            _db.LogRequest(new RequestLogEntry
            {
                Id = Guid.NewGuid().ToString(),
                Timestamp = DateTime.UtcNow,
                Provider = candidate.Provider.Descriptor.Id,
                Model = candidate.Model.ModelId,
                StatusCode = 200,
                LatencyMs = latency,
                TtfbMs = ttfbMs,
                Attempts = attempts,
                FailoverReason = priorFailoverReason
            });

            return new StreamDispatchResult(true, null, null, transformer.GetCollectedToolCalls());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (started && !ct.IsCancellationRequested && preTtfbCts.IsCancellationRequested)
        {
            var errFrame = JsonSerializer.Serialize(new
            {
                error = new
                {
                    message = $"Upstream stream stalled for {MidStreamIdleTimeoutMs / 1000}s with no data.",
                    type = "upstream_timeout"
                }
            });
            await WriteSseFrameAsync(context.Response, errFrame, ct).ConfigureAwait(false);
            await WriteSseFrameAsync(context.Response, "[DONE]", ct).ConfigureAwait(false);
            return new StreamDispatchResult(true, null, "stream_midstream_idle_timeout", transformer.GetCollectedToolCalls());
        }
        catch (OperationCanceledException) when (!started && !ct.IsCancellationRequested && preTtfbCts.IsCancellationRequested)
        {
            return new StreamDispatchResult(
                false,
                new UpstreamResponse
                {
                    IsError = true,
                    StatusCode = StatusCodes.Status408RequestTimeout,
                    UpstreamError = UpstreamErrorType.TimeoutOrServerError,
                    ErrorMessage = $"Upstream stream did not emit first token within {PreTtfbAttemptTimeoutMs / 1000}s."
                },
                "stream_pre_ttfb_timeout");
        }
        catch (Exception ex) when (!started && ex is HttpRequestException or IOException)
        {
            return new StreamDispatchResult(
                false,
                new UpstreamResponse
                {
                    IsError = true,
                    StatusCode = 502,
                    UpstreamError = UpstreamErrorType.NetworkError,
                    ErrorMessage = UpstreamErrorMapper.Redact(ex.Message)
                },
                "stream_network_error_pre_ttfb");
        }
        catch (InvalidOperationException ex) when (!started)
        {
            return new StreamDispatchResult(
                false,
                new UpstreamResponse
                {
                    IsError = true,
                    StatusCode = 502,
                    UpstreamError = UpstreamErrorType.TimeoutOrServerError,
                    ErrorMessage = UpstreamErrorMapper.Redact(ex.Message)
                },
                "stream_parse_error_pre_ttfb");
        }
        catch (Exception ex) when (started && ex is HttpRequestException or IOException or InvalidOperationException)
        {
            var errMsg = UpstreamErrorMapper.Redact(ex.Message);
            var errFrame = JsonSerializer.Serialize(new
            {
                error = new
                {
                    message = errMsg,
                    type = "network_error",
                    code = "stream_interrupted"
                }
            });
            try
            {
                await WriteSseFrameAsync(context.Response, errFrame, ct).ConfigureAwait(false);
                await WriteSseFrameAsync(context.Response, "[DONE]", ct).ConfigureAwait(false);
            }
            catch (Exception writeEx) when (writeEx is IOException or ObjectDisposedException)
            {
            }

            _db.LogRequest(new RequestLogEntry
            {
                Id = Guid.NewGuid().ToString(),
                Timestamp = DateTime.UtcNow,
                Provider = candidate.Provider.Descriptor.Id,
                Model = candidate.Model.ModelId,
                StatusCode = 200,
                LatencyMs = (int)totalSw.ElapsedMilliseconds,
                TtfbMs = ttfbMs,
                Attempts = attempts,
                FailoverReason = "post_ttfb_network_drop"
            });

            return new StreamDispatchResult(true, null, null, transformer.GetCollectedToolCalls());
        }
    }

    private static async Task WriteSseFrameAsync(HttpResponse response, string data, CancellationToken ct)
    {
        await response.WriteAsync($"data: {data}\n\n", ct).ConfigureAwait(false);
        await response.Body.FlushAsync(ct).ConfigureAwait(false);
    }

    private static Task WriteNonStreamingCompletionAsync(
        HttpContext context,
        UpstreamResponse upstream,
        string requestedModel,
        string resolvedModelId,
        CancellationToken ct)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json; charset=utf-8";

        var messageObj = new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = upstream.Content
        };

        if (!string.IsNullOrEmpty(upstream.ReasoningContent))
        {
            messageObj["reasoning_content"] = upstream.ReasoningContent;
        }

        if (upstream.ToolCalls is { Count: > 0 })
        {
            var tcArray = new JsonArray();
            foreach (var tc in upstream.ToolCalls)
            {
                var tcObj = new JsonObject
                {
                    ["id"] = tc.Id,
                    ["type"] = string.IsNullOrEmpty(tc.Type) ? "function" : tc.Type,
                    ["function"] = new JsonObject
                    {
                        ["name"] = tc.Name,
                        ["arguments"] = tc.Arguments
                    }
                };

                if (!string.IsNullOrEmpty(tc.ThoughtSignature))
                {
                    tcObj["extra_content"] = new JsonObject
                    {
                        ["google"] = new JsonObject
                        {
                            ["thought_signature"] = tc.ThoughtSignature
                        }
                    };
                }

                tcArray.Add(tcObj);
            }
            messageObj["tool_calls"] = tcArray;
        }

        var finishReason = upstream.FinishReason
            ?? (upstream.ToolCalls is { Count: > 0 } ? "tool_calls" : "stop");

        var root = new JsonObject
        {
            ["id"] = string.IsNullOrWhiteSpace(upstream.Id) ? $"chatcmpl-{Guid.NewGuid():N}" : upstream.Id,
            ["object"] = "chat.completion",
            ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = IsVirtualModel(requestedModel) ? resolvedModelId : requestedModel,
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = 0,
                    ["message"] = messageObj,
                    ["finish_reason"] = finishReason
                }
            },
            ["usage"] = new JsonObject
            {
                ["prompt_tokens"] = upstream.PromptTokens,
                ["completion_tokens"] = upstream.CompletionTokens,
                ["total_tokens"] = upstream.PromptTokens + upstream.CompletionTokens
            }
        };

        return context.Response.WriteAsync(root.ToJsonString(), ct);
    }

    private static bool ContainsVisionContent(ChatRequest request)
    {
        foreach (var msg in request.Messages)
        {
            if (msg.Content is { ValueKind: JsonValueKind.Array } arr)
            {
                foreach (var part in arr.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.Object &&
                        part.TryGetProperty("type", out var typeProp) &&
                        typeProp.ValueKind == JsonValueKind.String &&
                        (typeProp.GetString()?.Contains("image", StringComparison.OrdinalIgnoreCase) ?? false))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool HasRepeatedToolLoop(ChatRequest request)
    {
        var recentToolNames = new List<string>(3);
        for (var i = request.Messages.Count - 1; i >= 0 && recentToolNames.Count < 3; i--)
        {
            var msg = request.Messages[i];
            if (!string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase) ||
                msg.ToolCalls is not { Count: > 0 })
            {
                continue;
            }

            var tc0 = msg.ToolCalls[0];
            string? name = null;
            if (tc0.ValueKind == JsonValueKind.Object &&
                tc0.TryGetProperty("function", out var fnEl) &&
                fnEl.ValueKind == JsonValueKind.Object &&
                fnEl.TryGetProperty("name", out var nameEl) &&
                nameEl.ValueKind == JsonValueKind.String)
            {
                name = nameEl.GetString();
            }
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }
            recentToolNames.Add(name);
        }

        return recentToolNames.Count == 3 &&
               string.Equals(recentToolNames[0], recentToolNames[1], StringComparison.OrdinalIgnoreCase) &&
               string.Equals(recentToolNames[1], recentToolNames[2], StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCompactionRequest(ChatRequest request)
    {
        if (request.Tools is { Count: > 0 } || request.Messages.Count == 0)
        {
            return false;
        }

        // Inspect only the leading system message and trailing user message for compaction instructions
        static bool ContainsCompactionCue(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            return text.Contains("compact", StringComparison.OrdinalIgnoreCase) &&
                   (text.Contains("conversation", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("summarize", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("summary", StringComparison.OrdinalIgnoreCase)) ||
                   text.Contains("summarize the conversation", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("conversation history into a concise", StringComparison.OrdinalIgnoreCase);
        }

        if (request.Messages[0].Content is { } firstEl && ContainsCompactionCue(firstEl.GetRawText()))
        {
            return true;
        }

        var lastMsg = request.Messages[^1];
        return lastMsg.Content is { } lastEl && ContainsCompactionCue(lastEl.GetRawText());
    }

    private static int EstimateMinContextTokens(ChatRequest request)
    {
        var totalChars = request.Message?.Length ?? 0;
        foreach (var msg in request.Messages)
        {
            if (msg.Content is { } el)
            {
                totalChars += el.GetRawText().Length;
            }
        }
        if (request.Tools is { Count: > 0 })
        {
            foreach (var tool in request.Tools)
            {
                totalChars += tool.GetRawText().Length;
            }
        }
        return totalChars / 4;
    }

    private (double Reliability, double Speed) GetMetrics(string provider, string modelId)
    {
        var key = $"{provider}:{modelId}";
        if (_metrics.TryGetValue(key, out var m))
        {
            return (m.Reliability, m.Speed);
        }
        return SmartRouter.GetDefaultMetrics(provider, modelId);
    }

    private void RecordSuccessMetrics(string provider, string modelId, int latencyMs)
    {
        var key = $"{provider}:{modelId}";
        var speedScore = Math.Clamp(1.0 - (latencyMs / 15000.0), 0.1, 1.0);
        _metrics.AddOrUpdate(
            key,
            _ => new ModelMetrics(0.95, speedScore),
            (_, existing) => new ModelMetrics(
                existing.Reliability * 0.8 + 0.2,
                existing.Speed * 0.7 + speedScore * 0.3));
    }

    private void RecordFailureMetrics(string provider, string modelId)
    {
        var key = $"{provider}:{modelId}";
        _metrics.AddOrUpdate(
            key,
            _ => new ModelMetrics(0.4, 0.5),
            (_, existing) => new ModelMetrics(existing.Reliability * 0.6, existing.Speed));
    }

    private static void EnsureStreamStarted(
        HttpContext context,
        Stopwatch totalSw,
        long attemptStartMs,
        ref bool started,
        ref int ttfbMs)
    {
        if (started)
        {
            return;
        }
        started = true;
        ttfbMs = (int)(totalSw.ElapsedMilliseconds - attemptStartMs);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache";
    }

    private void ScheduleBackgroundProviderRefresh(string providerId)
    {
        if (_discovery is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!_inFlightRefreshes.TryAdd(providerId, 0))
        {
            return;
        }

        var token = _shutdownCts.Token;
        if (token.IsCancellationRequested)
        {
            _inFlightRefreshes.TryRemove(providerId, out _);
            return;
        }

        var task = Task.Run(async () =>
        {
            var acquired = false;
            try
            {
                await _refreshGate.WaitAsync(token).ConfigureAwait(false);
                acquired = true;
                await _discovery.RefreshProviderAsync(providerId, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Warning(ex, "Background provider refresh failed for {ProviderId}", providerId);
            }
            finally
            {
                if (acquired)
                {
                    _refreshGate.Release();
                }
                _inFlightRefreshes.TryRemove(providerId, out _);
            }
        }, CancellationToken.None);

        _backgroundTasks.TryAdd(task, 0);
        _ = task.ContinueWith(
            t => _backgroundTasks.TryRemove(t, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _shutdownCts.CancelAsync().ConfigureAwait(false);
        var pending = _backgroundTasks.Keys.ToArray();
        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }

        _shutdownCts.Dispose();
        _refreshGate.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _shutdownCts.Cancel();
        var pending = _backgroundTasks.Keys.ToArray();
        if (pending.Length > 0)
        {
            try
            {
                Task.WaitAll(pending, TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
            }
        }

        _shutdownCts.Dispose();
        _refreshGate.Dispose();
    }

    private sealed record CandidateRoute(ModelRecord Model, CredentialRecord Credential, ILlmProvider Provider);
    private sealed record StreamDispatchResult(
        bool StartedClientStream,
        UpstreamResponse? PreTtfbError,
        string? FailoverReason,
        IReadOnlyList<ToolCallInfo>? CollectedToolCalls = null);
    private sealed record ModelMetrics(double Reliability, double Speed);
}
