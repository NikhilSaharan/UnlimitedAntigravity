using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ModelHub.Core;

/// <summary>
/// Result of processing raw model output for reasoning blocks and rescued tool calls.
/// </summary>
public sealed record ToolRescueResult(
    string? CleanedContent,
    string? ReasoningContent,
    IReadOnlyList<ToolCallInfo> ToolCalls,
    bool RescuedFromText);

/// <summary>
/// Extracts &lt;think&gt; reasoning blocks, parses text-embedded tool calls
/// (&lt;tool_call&gt;, &lt;function=...&gt;, DeepSeek/Kimi markers, fenced JSON, bare JSON),
/// enforces the request's tool whitelist, and repairs malformed JSON arguments.
/// </summary>
public static partial class ToolRescueEngine
{
    [GeneratedRegex(@"<think(?:ing)?>([\s\S]*?)(?:</think(?:ing)?>|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ThinkTagRegex();

    [GeneratedRegex(@"<tool_call>\s*([\s\S]*?)\s*(?:</tool_call>|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ToolCallTagRegex();

    [GeneratedRegex(@"<function\s*=\s*([a-zA-Z0-9_\-\.]+)\s*>([\s\S]*?)(?:</function>|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FunctionEqualsTagRegex();

    [GeneratedRegex(@"<function\s+name\s*=\s*[""']([^""']+)[""']\s*>([\s\S]*?)(?:</function>|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FunctionAttrTagRegex();

    [GeneratedRegex(@"<parameter\s*=\s*([a-zA-Z0-9_\-\.]+)\s*>([\s\S]*?)</parameter>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ParameterTagRegex();

    [GeneratedRegex(@"<｜tool▁call▁begin｜>function<｜tool▁sep｜>([^\r\n<]+)\r?\n(?:```(?:json)?\r?\n)?([\s\S]*?)(?:\r?\n```)?<｜tool▁call▁end｜>", RegexOptions.Compiled)]
    private static partial Regex DeepSeekToolCallRegex();

    [GeneratedRegex(@"<\|tool_call_begin\|>(?:functions\.)?([a-zA-Z0-9_\-\.]+)(?::\d+)?<\|tool_call_argument_begin\|>([\s\S]*?)<\|tool_call_end\|>", RegexOptions.Compiled)]
    private static partial Regex KimiToolCallRegex();

    [GeneratedRegex(@"```(?:json|tool_call)?\s*\r?\n([\s\S]*?)```", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FencedCodeBlockRegex();

    [GeneratedRegex(@"</?｜?\|?tool[▁_]?calls?[▁_]?(?:section[▁_]?)?(?:begin|end)｜?\|?>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex WrapperTokenCleanupRegex();

    /// <summary>
    /// Extracts allowed tool function names from the request's tools array.
    /// Returns an empty set if no tools are defined or tool_choice is "none".
    /// </summary>
    public static IReadOnlySet<string> ExtractAllowedToolNames(ChatRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var set = new HashSet<string>(StringComparer.Ordinal);
        if (request.ToolChoice is { ValueKind: JsonValueKind.String } tc &&
            string.Equals(tc.GetString(), "none", StringComparison.OrdinalIgnoreCase))
        {
            return set;
        }

        if (request.Tools is null || request.Tools.Count == 0)
        {
            return set;
        }

        foreach (var tool in request.Tools)
        {
            if (tool.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (tool.TryGetProperty("function", out var fnProp) &&
                fnProp.ValueKind == JsonValueKind.Object &&
                fnProp.TryGetProperty("name", out var fnName) &&
                fnName.ValueKind == JsonValueKind.String)
            {
                var name = fnName.GetString();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    set.Add(name);
                }
            }
            else if (tool.TryGetProperty("name", out var rootName) &&
                     rootName.ValueKind == JsonValueKind.String)
            {
                var name = rootName.GetString();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    set.Add(name);
                }
            }
        }

        return set;
    }

    /// <summary>
    /// Extracts &lt;think&gt; and &lt;thinking&gt; blocks out of content into reasoning content.
    /// </summary>
    public static (string? CleanedContent, string? ReasoningContent) ExtractThinking(
        string? content,
        string? existingReasoning = null)
    {
        if (string.IsNullOrEmpty(content))
        {
            return (content, string.IsNullOrWhiteSpace(existingReasoning) ? null : existingReasoning);
        }

        var reasoningBuilder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(existingReasoning))
        {
            reasoningBuilder.Append(existingReasoning.Trim());
        }

        var foundThink = false;
        var cleaned = ThinkTagRegex().Replace(content, match =>
        {
            foundThink = true;
            var thought = match.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(thought))
            {
                if (reasoningBuilder.Length > 0)
                {
                    reasoningBuilder.Append('\n');
                }
                reasoningBuilder.Append(thought);
            }
            return string.Empty;
        });

        if (!foundThink)
        {
            return (content, string.IsNullOrWhiteSpace(existingReasoning) ? null : existingReasoning);
        }

        var finalContent = cleaned.Trim();
        var finalReasoning = reasoningBuilder.Length > 0 ? reasoningBuilder.ToString() : null;
        return (string.IsNullOrEmpty(finalContent) ? null : finalContent, finalReasoning);
    }

    /// <summary>
    /// Normalizes and repairs a complete upstream non-streaming response:
    /// extracts reasoning tags, rescues text-based tool calls (whitelist-checked),
    /// and repairs malformed JSON arguments on both rescued and native tool calls.
    /// </summary>
    public static UpstreamResponse ProcessResponse(ChatRequest request, UpstreamResponse response)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);

        if (response.IsError)
        {
            return response;
        }

        var allowedTools = ExtractAllowedToolNames(request);
        var (cleanedContent, reasoning) = ExtractThinking(response.Content, response.ReasoningContent);

        // 1. If upstream returned native tool_calls, repair any malformed arguments
        if (response.ToolCalls is { Count: > 0 })
        {
            var repairedNative = new List<ToolCallInfo>(response.ToolCalls.Count);
            foreach (var tc in response.ToolCalls)
            {
                repairedNative.Add(tc with
                {
                    Id = string.IsNullOrWhiteSpace(tc.Id) ? GenerateCallId() : tc.Id,
                    Type = string.IsNullOrWhiteSpace(tc.Type) ? "function" : tc.Type,
                    Arguments = JsonRepair.RepairOrEmptyObject(tc.Arguments)
                });
            }

            return response with
            {
                Content = cleanedContent,
                ReasoningContent = reasoning,
                ToolCalls = repairedNative,
                FinishReason = string.IsNullOrEmpty(response.FinishReason) ||
                               string.Equals(response.FinishReason, "stop", StringComparison.OrdinalIgnoreCase)
                    ? "tool_calls"
                    : response.FinishReason
            };
        }

        // 2. No native tool_calls: rescue from text if allowed tools exist
        if (allowedTools.Count == 0 || string.IsNullOrWhiteSpace(cleanedContent))
        {
            return response with
            {
                Content = cleanedContent,
                ReasoningContent = reasoning
            };
        }

        var rescued = RescueFromText(cleanedContent, allowedTools, reasoning);
        if (rescued.ToolCalls.Count == 0)
        {
            return response with
            {
                Content = rescued.CleanedContent,
                ReasoningContent = rescued.ReasoningContent
            };
        }

        return response with
        {
            Content = rescued.CleanedContent,
            ReasoningContent = rescued.ReasoningContent,
            ToolCalls = rescued.ToolCalls,
            FinishReason = "tool_calls"
        };
    }

    /// <summary>
    /// Parses &lt;think&gt; and embedded tool invocations from raw text using the tool whitelist.
    /// </summary>
    public static ToolRescueResult RescueFromText(
        string? rawText,
        IReadOnlySet<string> allowedToolNames,
        string? existingReasoning = null)
    {
        ArgumentNullException.ThrowIfNull(allowedToolNames);

        var (textAfterThink, reasoning) = ExtractThinking(rawText, existingReasoning);
        if (string.IsNullOrWhiteSpace(textAfterThink) || allowedToolNames.Count == 0)
        {
            return new ToolRescueResult(textAfterThink, reasoning, Array.Empty<ToolCallInfo>(), false);
        }

        var working = textAfterThink;
        var matchedSpans = new List<(int Start, int Length, List<ToolCallInfo> Calls)>();

        // 1. <tool_call>...</tool_call>
        CollectRegexMatches(working, ToolCallTagRegex(), matchedSpans, match =>
            ParseToolPayload(match.Groups[1].Value, allowedToolNames));

        // 2. <function=name>...</function> and <function name="...">...</function>
        CollectFunctionTagMatches(working, FunctionEqualsTagRegex(), matchedSpans, allowedToolNames);
        CollectFunctionTagMatches(working, FunctionAttrTagRegex(), matchedSpans, allowedToolNames);

        // 3. DeepSeek special tags
        CollectNamedBodyMatches(working, DeepSeekToolCallRegex(), matchedSpans, allowedToolNames);

        // 4. Kimi special tags
        CollectNamedBodyMatches(working, KimiToolCallRegex(), matchedSpans, allowedToolNames);

        // 5. Fenced ```json ... ``` blocks
        CollectRegexMatches(working, FencedCodeBlockRegex(), matchedSpans, match =>
            ParseJsonToolPayload(match.Groups[1].Value, allowedToolNames));

        // 6. Fallback: bare JSON objects when no tagged/fenced tool calls were found yet
        if (matchedSpans.Count == 0)
        {
            foreach (var (start, length) in ExtractBalancedJsonObjectSpans(working))
            {
                var slice = working.Substring(start, length);
                var parsed = ParseJsonToolPayload(slice, allowedToolNames);
                if (parsed.Count > 0)
                {
                    matchedSpans.Add((start, length, parsed));
                }
            }
        }

        if (matchedSpans.Count == 0)
        {
            return new ToolRescueResult(textAfterThink, reasoning, Array.Empty<ToolCallInfo>(), false);
        }

        // Sort non-overlapping spans in document order and deduplicate overlapping captures
        var nonOverlapping = ResolveNonOverlappingSpans(matchedSpans);
        var rescuedCalls = new List<ToolCallInfo>();
        var remaining = new StringBuilder(working.Length);
        var cursor = 0;

        foreach (var span in nonOverlapping)
        {
            if (span.Start > cursor)
            {
                remaining.Append(working, cursor, span.Start - cursor);
            }
            rescuedCalls.AddRange(span.Calls);
            cursor = span.Start + span.Length;
        }

        if (cursor < working.Length)
        {
            remaining.Append(working, cursor, working.Length - cursor);
        }

        var cleaned = WrapperTokenCleanupRegex().Replace(remaining.ToString(), string.Empty).Trim();
        return new ToolRescueResult(
            string.IsNullOrEmpty(cleaned) ? null : cleaned,
            reasoning,
            rescuedCalls,
            rescuedCalls.Count > 0);
    }

    private static void CollectRegexMatches(
        string text,
        Regex regex,
        List<(int Start, int Length, List<ToolCallInfo> Calls)> target,
        Func<Match, List<ToolCallInfo>> parser)
    {
        foreach (Match match in regex.Matches(text))
        {
            if (!match.Success)
            {
                continue;
            }

            var calls = parser(match);
            if (calls.Count > 0)
            {
                target.Add((match.Index, match.Length, calls));
            }
        }
    }

    private static void CollectFunctionTagMatches(
        string text,
        Regex regex,
        List<(int Start, int Length, List<ToolCallInfo> Calls)> target,
        IReadOnlySet<string> allowedTools)
    {
        foreach (Match match in regex.Matches(text))
        {
            if (!match.Success)
            {
                continue;
            }

            var name = match.Groups[1].Value.Trim();
            if (!allowedTools.Contains(name))
            {
                continue;
            }

            var args = ParseArgumentsBody(match.Groups[2].Value);
            target.Add((match.Index, match.Length, new List<ToolCallInfo>
            {
                BuildToolCall(name, args)
            }));
        }
    }

    private static void CollectNamedBodyMatches(
        string text,
        Regex regex,
        List<(int Start, int Length, List<ToolCallInfo> Calls)> target,
        IReadOnlySet<string> allowedTools)
    {
        foreach (Match match in regex.Matches(text))
        {
            if (!match.Success)
            {
                continue;
            }

            var name = match.Groups[1].Value.Trim();
            if (!allowedTools.Contains(name))
            {
                continue;
            }

            var args = JsonRepair.RepairOrEmptyObject(match.Groups[2].Value);
            target.Add((match.Index, match.Length, new List<ToolCallInfo>
            {
                BuildToolCall(name, args)
            }));
        }
    }

    private static List<ToolCallInfo> ParseToolPayload(string inner, IReadOnlySet<string> allowedTools)
    {
        var trimmed = inner.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return new List<ToolCallInfo>();
        }

        // Support <tool_call><function=name>...</function></tool_call> nested format
        var nestedMatches = FunctionEqualsTagRegex().Matches(trimmed);
        if (nestedMatches.Count > 0)
        {
            var nestedCalls = new List<ToolCallInfo>();
            foreach (Match m in nestedMatches)
            {
                var name = m.Groups[1].Value.Trim();
                if (allowedTools.Contains(name))
                {
                    nestedCalls.Add(BuildToolCall(name, ParseArgumentsBody(m.Groups[2].Value)));
                }
            }
            if (nestedCalls.Count > 0)
            {
                return nestedCalls;
            }
        }

        return ParseJsonToolPayload(trimmed, allowedTools);
    }

    private static List<ToolCallInfo> ParseJsonToolPayload(string rawJson, IReadOnlySet<string> allowedTools)
    {
        var calls = new List<ToolCallInfo>();
        if (!JsonRepair.TryRepair(rawJson, out var repaired))
        {
            return calls;
        }

        try
        {
            using var doc = JsonDocument.Parse(repaired);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (TryExtractSingleJsonCall(root, allowedTools, out var single))
                {
                    calls.Add(single);
                }
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        TryExtractSingleJsonCall(item, allowedTools, out var itemCall))
                    {
                        calls.Add(itemCall);
                    }
                }
            }
        }
        catch (JsonException)
        {
            return new List<ToolCallInfo>();
        }

        return calls;
    }

    private static bool TryExtractSingleJsonCall(
        JsonElement obj,
        IReadOnlySet<string> allowedTools,
        out ToolCallInfo call)
    {
        call = new ToolCallInfo();
        string? name = null;
        JsonElement? argsElement = null;
        string? id = null;

        if (obj.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
        {
            id = idProp.GetString();
        }

        if (obj.TryGetProperty("function", out var fnProp) && fnProp.ValueKind == JsonValueKind.Object)
        {
            if (fnProp.TryGetProperty("name", out var nProp) && nProp.ValueKind == JsonValueKind.String)
            {
                name = nProp.GetString();
            }

            if (fnProp.TryGetProperty("arguments", out var aProp))
            {
                argsElement = aProp;
            }
            else if (fnProp.TryGetProperty("parameters", out var pProp))
            {
                argsElement = pProp;
            }
        }
        else
        {
            if (obj.TryGetProperty("name", out var nProp) && nProp.ValueKind == JsonValueKind.String)
            {
                name = nProp.GetString();
            }
            else if (obj.TryGetProperty("tool", out var tProp) && tProp.ValueKind == JsonValueKind.String)
            {
                name = tProp.GetString();
            }

            if (obj.TryGetProperty("arguments", out var aProp))
            {
                argsElement = aProp;
            }
            else if (obj.TryGetProperty("parameters", out var pProp))
            {
                argsElement = pProp;
            }
            else if (obj.TryGetProperty("input", out var iProp))
            {
                argsElement = iProp;
            }
        }

        if (string.IsNullOrWhiteSpace(name) || !allowedTools.Contains(name.Trim()))
        {
            return false;
        }

        var argsJson = SerializeArgumentsElement(argsElement);
        call = BuildToolCall(name.Trim(), argsJson, id);
        return true;
    }

    private static string SerializeArgumentsElement(JsonElement? argsElement)
    {
        if (argsElement is null)
        {
            return "{}";
        }

        var el = argsElement.Value;
        return el.ValueKind switch
        {
            JsonValueKind.Object or JsonValueKind.Array => el.GetRawText(),
            JsonValueKind.String => JsonRepair.RepairOrEmptyObject(el.GetString()),
            JsonValueKind.Null or JsonValueKind.Undefined => "{}",
            _ => JsonRepair.RepairOrEmptyObject(el.GetRawText())
        };
    }

    private static string ParseArgumentsBody(string rawBody)
    {
        var trimmed = rawBody.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return "{}";
        }

        // Check <parameter=key>value</parameter> XML parameter syntax (Qwen3 style)
        var paramMatches = ParameterTagRegex().Matches(trimmed);
        if (paramMatches.Count > 0)
        {
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (Match m in paramMatches)
            {
                var key = m.Groups[1].Value.Trim();
                var rawVal = m.Groups[2].Value.Trim();
                dict[key] = ParseXmlParameterValue(rawVal);
            }
            return JsonSerializer.Serialize(dict);
        }

        return JsonRepair.RepairOrEmptyObject(trimmed);
    }

    private static object? ParseXmlParameterValue(string rawVal)
    {
        if (string.Equals(rawVal, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (string.Equals(rawVal, "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (string.Equals(rawVal, "null", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (long.TryParse(rawVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lVal))
        {
            return lVal;
        }
        if (double.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var dVal))
        {
            return dVal;
        }
        if ((rawVal.StartsWith('{') || rawVal.StartsWith('[')) &&
            JsonRepair.TryRepair(rawVal, out var repaired))
        {
            try
            {
                using var doc = JsonDocument.Parse(repaired);
                return doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                // Fallback to raw string
            }
        }
        return rawVal;
    }

    private static List<(int Start, int Length)> ExtractBalancedJsonObjectSpans(string text)
    {
        var spans = new List<(int Start, int Length)>();
        var depth = 0;
        var start = -1;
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

            if (c is '"' or '\'')
            {
                if (depth > 0)
                {
                    inString = true;
                    quoteChar = c;
                }
                continue;
            }

            if (c == '{')
            {
                if (depth == 0)
                {
                    start = i;
                }
                depth++;
            }
            else if (c == '}' && depth > 0)
            {
                depth--;
                if (depth == 0 && start >= 0)
                {
                    spans.Add((start, i - start + 1));
                    start = -1;
                }
            }
        }

        if (depth > 0 && start >= 0)
        {
            spans.Add((start, text.Length - start));
        }

        return spans;
    }

    private static List<(int Start, int Length, List<ToolCallInfo> Calls)> ResolveNonOverlappingSpans(
        List<(int Start, int Length, List<ToolCallInfo> Calls)> spans)
    {
        var ordered = spans
            .OrderBy(s => s.Start)
            .ThenByDescending(s => s.Length)
            .ToList();

        var result = new List<(int Start, int Length, List<ToolCallInfo> Calls)>();
        var lastEnd = 0;
        foreach (var span in ordered)
        {
            if (span.Start >= lastEnd)
            {
                result.Add(span);
                lastEnd = span.Start + span.Length;
            }
        }

        return result;
    }

    private static ToolCallInfo BuildToolCall(string name, string arguments, string? id = null) =>
        new()
        {
            Id = string.IsNullOrWhiteSpace(id) ? GenerateCallId() : id,
            Type = "function",
            Name = name,
            Arguments = arguments
        };

    public static string GenerateCallId() =>
        $"call_{Guid.NewGuid().ToString("N")[..16]}";
}
