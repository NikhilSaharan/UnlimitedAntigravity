using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelHub.Core;
using ModelHub.Providers;

namespace ModelHub.Gateway;

/// <summary>
/// Stateful per-stream SSE frame transformer that:
/// 1) Extracts &lt;think&gt;/&lt;thinking&gt; tags into delta.reasoning_content across split chunks,
/// 2) Rescues text-embedded tool calls (&lt;tool_call&gt;, &lt;function=...&gt;, DeepSeek/Kimi markers, fenced/bare JSON)
///    validated against the request tool whitelist with JSON argument repair,
/// 3) Captures and caches Gemini thought signatures from streaming tool_calls.
/// </summary>
public sealed class StreamingResponseTransformer
{
    private enum Mode
    {
        Normal,
        InsideThink,
        BufferingToolCandidate
    }

    private static readonly string[] ThinkOpenTags = ["<think>", "<thinking>"];
    private static readonly string[] ThinkCloseTags = ["</think>", "</thinking>"];
    private static readonly string[] ToolOpenTriggers =
    [
        "<tool_call>",
        "<function=",
        "<function ",
        "```",
        "<｜tool▁call",
        "<｜tool▁calls",
        "<|tool_call",
        "<|tool_calls"
    ];

    private readonly IReadOnlySet<string> _allowedTools;
    private readonly string _responseModel;
    private readonly ThoughtSignatureCache? _thoughtSignatureCache;

    private Mode _mode = Mode.Normal;
    private string _activeThinkCloseTag = "</think>";
    private string? _activeToolCloseTrigger;
    private readonly StringBuilder _buffer = new();
    private bool _emittedAnyDeltaContent;
    private bool _seenNativeToolCalls;
    private int _nextToolIndex;
    private bool _emittedRescuedToolCalls;
    private string _chunkId = $"chatcmpl-{Guid.NewGuid():N}";
    private long _created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private readonly Dictionary<int, NativeToolAccumulator> _nativeTools = new();
    private readonly List<ToolCallInfo> _rescuedTools = new();

    private sealed class NativeToolAccumulator
    {
        public string Id { get; set; } = string.Empty;
        public string Type { get; set; } = "function";
        public string Name { get; set; } = string.Empty;
        public StringBuilder Arguments { get; } = new();
        public string? ThoughtSignature { get; set; }
    }

    public StreamingResponseTransformer(
        ChatRequest request,
        string responseModel,
        ThoughtSignatureCache? thoughtSignatureCache = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        _allowedTools = ToolRescueEngine.ExtractAllowedToolNames(request);
        _responseModel = responseModel;
        _thoughtSignatureCache = thoughtSignatureCache;
    }

    /// <summary>
    /// All structured tool calls observed or rescued during the stream (for sticky tracking &amp; signature caching).
    /// </summary>
    public IReadOnlyList<ToolCallInfo> GetCollectedToolCalls()
    {
        var list = new List<ToolCallInfo>(_nativeTools.Count + _rescuedTools.Count);
        foreach (var kvp in _nativeTools)
        {
            var acc = kvp.Value;
            list.Add(new ToolCallInfo
            {
                Id = acc.Id,
                Type = acc.Type,
                Name = acc.Name,
                Arguments = acc.Arguments.ToString(),
                ThoughtSignature = acc.ThoughtSignature
            });
        }
        list.AddRange(_rescuedTools);
        return list;
    }

    /// <summary>
    /// Processes one parsed upstream SSE JSON frame and returns 0..N JSON frame strings to emit.
    /// </summary>
    public IReadOnlyList<string> ProcessJsonFrame(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return Array.Empty<string>();
        }

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(rawJson)?.AsObject();
        }
        catch (JsonException)
        {
            return [rawJson];
        }

        if (root is null)
        {
            return [rawJson];
        }

        if (root["id"] is JsonValue idVal && idVal.TryGetValue<string>(out var idStr) && !string.IsNullOrWhiteSpace(idStr))
        {
            _chunkId = idStr;
        }
        if (root["created"] is JsonValue createdVal && createdVal.TryGetValue<long>(out var createdTs))
        {
            _created = createdTs;
        }

        if (root["choices"] is not JsonArray choices || choices.Count == 0 || choices[0] is not JsonObject choice0)
        {
            return [rawJson];
        }

        var finishReason = choice0["finish_reason"]?.GetValueKind() == JsonValueKind.String
            ? choice0["finish_reason"]!.GetValue<string>()
            : null;

        var delta = choice0["delta"] as JsonObject;
        if (delta is null)
        {
            if (!string.IsNullOrEmpty(finishReason))
            {
                return FinalizeAndEmitPending(root, choice0, finishReason);
            }
            return [rawJson];
        }

        // Track native tool_calls deltas & thought signatures
        if (delta["tool_calls"] is JsonArray tcArray && tcArray.Count > 0)
        {
            _seenNativeToolCalls = true;
            CaptureNativeToolCalls(tcArray);
        }

        var contentText = delta["content"]?.GetValueKind() == JsonValueKind.String
            ? delta["content"]!.GetValue<string>()
            : null;

        // If this delta doesn't contain string content, handle finish_reason flush if needed
        if (contentText is null)
        {
            if (!string.IsNullOrEmpty(finishReason))
            {
                return FinalizeAndEmitPending(root, choice0, finishReason);
            }
            return [rawJson];
        }

        // Transform delta.content into reasoning_content / normal content / rescued tool_calls
        var outputs = new List<string>();
        var baseMetadata = CloneMetadataDelta(delta);

        _buffer.Append(contentText);
        DrainBuffer(outputs, baseMetadata, isStreamEnd: !string.IsNullOrEmpty(finishReason));

        if (!string.IsNullOrEmpty(finishReason))
        {
            CacheAllNativeThoughtSignatures();
            if (_emittedRescuedToolCalls && string.Equals(finishReason, "stop", StringComparison.OrdinalIgnoreCase))
            {
                choice0["finish_reason"] = "tool_calls";
            }

            // Emit trailing finish frame (preserving usage/role if present without re-emitting raw content)
            delta.Remove("content");
            if (delta.Count > 0 || choice0["finish_reason"] is not null || root["usage"] is not null)
            {
                outputs.Add(root.ToJsonString());
            }
        }
        else if (outputs.Count == 0 && (delta["reasoning_content"] is not null || delta["tool_calls"] is not null || delta["role"] is not null))
        {
            // Keep non-content delta fields (e.g., initial role chunk) even if content is currently buffered in a tag
            delta.Remove("content");
            if (delta.Count > 0)
            {
                outputs.Add(root.ToJsonString());
            }
        }

        return outputs;
    }

    /// <summary>
    /// Flushes any trailing buffered text or incomplete tool/think tag when upstream ends with [DONE] or EOF.
    /// </summary>
    public IReadOnlyList<string> FlushRemaining()
    {
        CacheAllNativeThoughtSignatures();

        if (_buffer.Length == 0 && !_emittedRescuedToolCalls)
        {
            return Array.Empty<string>();
        }

        var outputs = new List<string>();
        if (_buffer.Length > 0)
        {
            DrainBuffer(outputs, metadataDelta: null, isStreamEnd: true);
        }

        if (_emittedRescuedToolCalls)
        {
            outputs.Add(BuildFinishChunk("tool_calls"));
        }

        return outputs;
    }

    private List<string> FinalizeAndEmitPending(JsonObject root, JsonObject choice0, string finishReason)
    {
        var outputs = new List<string>();
        if (_buffer.Length > 0)
        {
            DrainBuffer(outputs, metadataDelta: null, isStreamEnd: true);
        }

        CacheAllNativeThoughtSignatures();
        if (_emittedRescuedToolCalls && string.Equals(finishReason, "stop", StringComparison.OrdinalIgnoreCase))
        {
            choice0["finish_reason"] = "tool_calls";
        }

        outputs.Add(root.ToJsonString());
        return outputs;
    }

    private void DrainBuffer(List<string> outputs, JsonObject? metadataDelta, bool isStreamEnd)
    {
        while (_buffer.Length > 0)
        {
            var current = _buffer.ToString();

            if (_mode == Mode.InsideThink)
            {
                var closeIdx = current.IndexOf(_activeThinkCloseTag, StringComparison.OrdinalIgnoreCase);
                if (closeIdx >= 0)
                {
                    if (closeIdx > 0)
                    {
                        outputs.Add(BuildDeltaChunk(reasoningContent: current[..closeIdx], extraFields: metadataDelta));
                        metadataDelta = null;
                    }
                    _buffer.Remove(0, closeIdx + _activeThinkCloseTag.Length);
                    _mode = Mode.Normal;
                    continue;
                }

                if (isStreamEnd)
                {
                    outputs.Add(BuildDeltaChunk(reasoningContent: current, extraFields: metadataDelta));
                    _buffer.Clear();
                    _mode = Mode.Normal;
                    break;
                }

                var holdBack = FindPartialSuffixLength(current, ThinkCloseTags);
                var emitLen = current.Length - holdBack;
                if (emitLen > 0)
                {
                    outputs.Add(BuildDeltaChunk(reasoningContent: current[..emitLen], extraFields: metadataDelta));
                    _buffer.Remove(0, emitLen);
                }
                break;
            }

            if (_mode == Mode.BufferingToolCandidate)
            {
                if (TryCloseAndEmitToolCandidate(current, outputs, isStreamEnd))
                {
                    continue;
                }

                // Still waiting for closing trigger before end of stream
                break;
            }

            // Mode.Normal: scan for earliest <think> or tool trigger
            var nextThink = FindEarliestMatch(current, ThinkOpenTags);
            (int Index, string? CloseTag) nextTool = (_allowedTools.Count > 0 && !_seenNativeToolCalls)
                ? FindEarliestToolTrigger(current, allowLeadingBareJson: !_emittedAnyDeltaContent)
                : (-1, null);

            if (nextThink.Index >= 0 && (nextTool.Index < 0 || nextThink.Index <= nextTool.Index))
            {
                if (nextThink.Index > 0)
                {
                    var textBefore = current[..nextThink.Index];
                    EmitNormalContent(outputs, textBefore, ref metadataDelta);
                }

                _activeThinkCloseTag = nextThink.Tag.Equals("<thinking>", StringComparison.OrdinalIgnoreCase)
                    ? "</thinking>"
                    : "</think>";
                _buffer.Remove(0, nextThink.Index + nextThink.Tag.Length);
                _mode = Mode.InsideThink;
                continue;
            }

            if (nextTool.Index >= 0)
            {
                if (nextTool.Index > 0)
                {
                    var textBefore = current[..nextTool.Index];
                    EmitNormalContent(outputs, textBefore, ref metadataDelta);
                    _buffer.Remove(0, nextTool.Index);
                }

                _activeToolCloseTrigger = nextTool.CloseTag;
                _mode = Mode.BufferingToolCandidate;
                continue;
            }

            if (isStreamEnd)
            {
                EmitNormalContent(outputs, current, ref metadataDelta);
                _buffer.Clear();
                break;
            }

            // Hold back only a tiny trailing prefix that might turn into <think> or a tool trigger
            var partialLen = CalculateNormalHoldbackLength(current);
            var safeLen = current.Length - partialLen;
            if (safeLen > 0)
            {
                EmitNormalContent(outputs, current[..safeLen], ref metadataDelta);
                _buffer.Remove(0, safeLen);
            }
            break;
        }
    }

    private bool TryCloseAndEmitToolCandidate(string current, List<string> outputs, bool isStreamEnd)
    {
        var readyToEvaluate = false;
        var consumeLength = current.Length;

        if (_activeToolCloseTrigger is null)
        {
            // Bare JSON object mode: check balanced braces
            if (TryFindBalancedObjectEnd(current, out var endIdx))
            {
                readyToEvaluate = true;
                consumeLength = endIdx + 1;
            }
            else if (isStreamEnd)
            {
                readyToEvaluate = true;
            }
        }
        else if (_activeToolCloseTrigger == "```")
        {
            // Skip opening ``` line
            var firstNewline = current.IndexOf('\n', StringComparison.Ordinal);
            if (firstNewline >= 0)
            {
                var closeIdx = current.IndexOf("```", firstNewline + 1, StringComparison.Ordinal);
                if (closeIdx >= 0)
                {
                    readyToEvaluate = true;
                    consumeLength = closeIdx + 3;
                }
            }
            if (!readyToEvaluate && isStreamEnd)
            {
                readyToEvaluate = true;
            }
        }
        else
        {
            var closeIdx = current.IndexOf(_activeToolCloseTrigger, StringComparison.OrdinalIgnoreCase);
            if (closeIdx >= 0)
            {
                readyToEvaluate = true;
                consumeLength = closeIdx + _activeToolCloseTrigger.Length;
            }
            else if (isStreamEnd)
            {
                readyToEvaluate = true;
            }
        }

        if (!readyToEvaluate)
        {
            return false;
        }

        var block = current[..consumeLength];
        _buffer.Remove(0, consumeLength);
        _mode = Mode.Normal;
        _activeToolCloseTrigger = null;

        var rescued = ToolRescueEngine.RescueFromText(block, _allowedTools);
        if (rescued.ToolCalls.Count > 0)
        {
            if (!string.IsNullOrEmpty(rescued.ReasoningContent))
            {
                outputs.Add(BuildDeltaChunk(reasoningContent: rescued.ReasoningContent));
            }
            if (!string.IsNullOrEmpty(rescued.CleanedContent))
            {
                EmitNormalContentNoRef(outputs, rescued.CleanedContent);
            }

            foreach (var tc in rescued.ToolCalls)
            {
                _rescuedTools.Add(tc);
                outputs.Add(BuildToolCallDeltaChunk(_nextToolIndex++, tc));
                _emittedRescuedToolCalls = true;
            }
        }
        else
        {
            // Not a valid whitelisted tool call (e.g. normal markdown code fence): emit verbatim as content
            EmitNormalContentNoRef(outputs, block);
        }

        return true;
    }

    private void EmitNormalContent(List<string> outputs, string text, ref JsonObject? metadataDelta)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        if (!string.IsNullOrWhiteSpace(text))
        {
            _emittedAnyDeltaContent = true;
        }
        outputs.Add(BuildDeltaChunk(content: text, extraFields: metadataDelta));
        metadataDelta = null;
    }

    private void EmitNormalContentNoRef(List<string> outputs, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        if (!string.IsNullOrWhiteSpace(text))
        {
            _emittedAnyDeltaContent = true;
        }
        outputs.Add(BuildDeltaChunk(content: text));
    }

    private static (int Index, string? CloseTag) FindEarliestToolTrigger(string text, bool allowLeadingBareJson)
    {
        var bestIdx = -1;
        string? bestClose = null;

        foreach (var trigger in ToolOpenTriggers)
        {
            var idx = text.IndexOf(trigger, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && (bestIdx < 0 || idx < bestIdx))
            {
                bestIdx = idx;
                bestClose = trigger switch
                {
                    "<tool_call>" => "</tool_call>",
                    "<function=" or "<function " => "</function>",
                    "```" => "```",
                    "<｜tool▁call" => "<｜tool▁call▁end｜>",
                    "<｜tool▁calls" => "<｜tool▁calls▁end｜>",
                    "<|tool_call" => "<|tool_call_end|>",
                    "<|tool_calls" => "<|tool_calls_section_end|>",
                    _ => null
                };
            }
        }

        if (allowLeadingBareJson)
        {
            for (var i = 0; i < text.Length; i++)
            {
                if (char.IsWhiteSpace(text[i]))
                {
                    continue;
                }
                if (text[i] == '{' && (bestIdx < 0 || i < bestIdx))
                {
                    bestIdx = i;
                    bestClose = null;
                }
                break;
            }
        }

        return (bestIdx, bestClose);
    }

    private int CalculateNormalHoldbackLength(string current)
    {
        var hold = FindPartialSuffixLength(current, ThinkOpenTags);
        if (_allowedTools.Count > 0 && !_seenNativeToolCalls)
        {
            var toolHold = FindPartialSuffixLength(current, ToolOpenTriggers);
            if (toolHold > hold)
            {
                hold = toolHold;
            }
        }
        return hold;
    }

    private static (int Index, string Tag) FindEarliestMatch(string text, string[] candidates)
    {
        var bestIdx = -1;
        var bestTag = string.Empty;
        foreach (var tag in candidates)
        {
            var idx = text.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && (bestIdx < 0 || idx < bestIdx))
            {
                bestIdx = idx;
                bestTag = tag;
            }
        }
        return (bestIdx, bestTag);
    }

    private static int FindPartialSuffixLength(string text, string[] tags)
    {
        var maxHold = 0;
        foreach (var tag in tags)
        {
            var maxPrefixLen = Math.Min(tag.Length - 1, text.Length);
            for (var len = maxPrefixLen; len >= 1; len--)
            {
                var suffix = text.AsSpan(text.Length - len, len);
                if (suffix.Equals(tag.AsSpan(0, len), StringComparison.OrdinalIgnoreCase))
                {
                    if (len > maxHold)
                    {
                        maxHold = len;
                    }
                    break;
                }
            }
        }
        return maxHold;
    }

    private static bool TryFindBalancedObjectEnd(string text, out int endIdx)
    {
        var depth = 0;
        var inString = false;
        var quoteChar = '"';
        var escape = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (escape)
            {
                escape = false;
                continue;
            }

            if (inString)
            {
                if (c == '\\')
                {
                    escape = true;
                }
                else if (c == quoteChar)
                {
                    inString = false;
                }
                continue;
            }

            if (c is '"' or '\'' && depth > 0)
            {
                inString = true;
                quoteChar = c;
            }
            else if (c == '{')
            {
                depth++;
            }
            else if (c == '}' && depth > 0)
            {
                depth--;
                if (depth == 0)
                {
                    endIdx = i;
                    return true;
                }
            }
        }

        endIdx = -1;
        return false;
    }

    private void CaptureNativeToolCalls(JsonArray tcArray)
    {
        foreach (var node in tcArray)
        {
            if (node is not JsonObject tcObj)
            {
                continue;
            }

            var index = tcObj["index"] is JsonValue idxVal && idxVal.TryGetValue<int>(out var idx) ? idx : 0;
            if (index >= _nextToolIndex)
            {
                _nextToolIndex = index + 1;
            }

            if (!_nativeTools.TryGetValue(index, out var acc))
            {
                acc = new NativeToolAccumulator();
                _nativeTools[index] = acc;
            }

            if (tcObj["id"] is JsonValue idVal && idVal.TryGetValue<string>(out var id) && !string.IsNullOrEmpty(id))
            {
                acc.Id = id;
            }
            if (tcObj["type"] is JsonValue typeVal && typeVal.TryGetValue<string>(out var type) && !string.IsNullOrEmpty(type))
            {
                acc.Type = type;
            }

            if (tcObj["function"] is JsonObject fnObj)
            {
                if (fnObj["name"] is JsonValue nVal && nVal.TryGetValue<string>(out var name) && !string.IsNullOrEmpty(name))
                {
                    acc.Name = name;
                }
                if (fnObj["arguments"] is JsonValue aVal && aVal.TryGetValue<string>(out var args))
                {
                    acc.Arguments.Append(args);
                }
            }

            var thoughtSig = tcObj["extra_content"]?["google"]?["thought_signature"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(thoughtSig))
            {
                acc.ThoughtSignature = thoughtSig;
                _thoughtSignatureCache?.Set(acc.Id, acc.Name, acc.Arguments.ToString(), thoughtSig);
            }
        }
    }

    private void CacheAllNativeThoughtSignatures()
    {
        if (_thoughtSignatureCache is null)
        {
            return;
        }

        foreach (var acc in _nativeTools.Values)
        {
            if (!string.IsNullOrEmpty(acc.ThoughtSignature))
            {
                _thoughtSignatureCache.Set(acc.Id, acc.Name, acc.Arguments.ToString(), acc.ThoughtSignature);
            }
        }
    }

    private static JsonObject? CloneMetadataDelta(JsonObject delta)
    {
        JsonObject? copy = null;
        foreach (var kvp in delta)
        {
            if (string.Equals(kvp.Key, "content", StringComparison.Ordinal))
            {
                continue;
            }
            copy ??= new JsonObject();
            copy[kvp.Key] = kvp.Value?.DeepClone();
        }
        return copy;
    }

    private string BuildDeltaChunk(string? content = null, string? reasoningContent = null, JsonObject? extraFields = null)
    {
        var delta = extraFields ?? new JsonObject();
        if (content is not null)
        {
            delta["content"] = content;
        }
        if (reasoningContent is not null)
        {
            delta["reasoning_content"] = reasoningContent;
        }

        return new JsonObject
        {
            ["id"] = _chunkId,
            ["object"] = "chat.completion.chunk",
            ["created"] = _created,
            ["model"] = _responseModel,
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = 0,
                    ["delta"] = delta,
                    ["finish_reason"] = null
                }
            }
        }.ToJsonString();
    }

    private string BuildToolCallDeltaChunk(int index, ToolCallInfo tc)
    {
        var tcObj = new JsonObject
        {
            ["index"] = index,
            ["id"] = string.IsNullOrEmpty(tc.Id) ? ToolRescueEngine.GenerateCallId() : tc.Id,
            ["type"] = string.IsNullOrEmpty(tc.Type) ? "function" : tc.Type,
            ["function"] = new JsonObject
            {
                ["name"] = tc.Name,
                ["arguments"] = tc.Arguments
            }
        };

        return new JsonObject
        {
            ["id"] = _chunkId,
            ["object"] = "chat.completion.chunk",
            ["created"] = _created,
            ["model"] = _responseModel,
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = 0,
                    ["delta"] = new JsonObject
                    {
                        ["tool_calls"] = new JsonArray { tcObj }
                    },
                    ["finish_reason"] = null
                }
            }
        }.ToJsonString();
    }

    private string BuildFinishChunk(string finishReason)
    {
        return new JsonObject
        {
            ["id"] = _chunkId,
            ["object"] = "chat.completion.chunk",
            ["created"] = _created,
            ["model"] = _responseModel,
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = 0,
                    ["delta"] = new JsonObject(),
                    ["finish_reason"] = finishReason
                }
            }
        }.ToJsonString();
    }
}
