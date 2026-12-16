using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace ModelHub.Core;

/// <summary>
/// Lightweight state-machine JSON repair utility for malformed LLM tool-call arguments.
/// Handles unescaped quotes, raw newlines, trailing commas, single quotes, unquoted keys,
/// Python literals (True/False/None), comments, double-encoded JSON, and truncated closures.
/// </summary>
public static class JsonRepair
{
    /// <summary>
    /// Attempts to validate or repair <paramref name="input"/> into valid JSON.
    /// Returns "{}" if input is null, empty, or cannot be repaired into valid JSON.
    /// </summary>
    public static string RepairOrEmptyObject(string? input)
    {
        return TryRepair(input, out var repaired) ? repaired : "{}";
    }

    /// <summary>
    /// Attempts to validate or repair <paramref name="input"/> into valid JSON.
    /// </summary>
    public static bool TryRepair(string? input, out string repairedJson)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            repairedJson = "{}";
            return true;
        }

        var trimmed = StripCodeFence(input.Trim());
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            repairedJson = "{}";
            return true;
        }

        // Fast path: already valid JSON (or double-encoded JSON string)
        if (TryParseValidJson(trimmed, out var fastResult))
        {
            repairedJson = fastResult;
            return true;
        }

        // Try extracting from surrounding prose if it doesn't start with { or [
        var candidate = trimmed;
        if (candidate[0] != '{' && candidate[0] != '[')
        {
            var firstObj = candidate.IndexOf('{', StringComparison.Ordinal);
            var firstArr = candidate.IndexOf('[', StringComparison.Ordinal);
            var start = (firstObj, firstArr) switch
            {
                (< 0, < 0) => -1,
                (< 0, _) => firstArr,
                (_, < 0) => firstObj,
                _ => Math.Min(firstObj, firstArr)
            };

            if (start >= 0)
            {
                candidate = candidate[start..];
                if (TryParseValidJson(candidate, out fastResult))
                {
                    repairedJson = fastResult;
                    return true;
                }
            }
        }

        var repaired = RunRepairStateMachine(candidate);
        if (TryParseValidJson(repaired, out var finalResult))
        {
            repairedJson = finalResult;
            return true;
        }

        repairedJson = input;
        return false;
    }

    private static bool TryParseValidJson(string json, out string normalized)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.String)
            {
                var inner = doc.RootElement.GetString();
                if (!string.IsNullOrWhiteSpace(inner))
                {
                    var innerTrimmed = inner.Trim();
                    if ((innerTrimmed.StartsWith('{') || innerTrimmed.StartsWith('[')) &&
                        TryParseValidJsonDirect(innerTrimmed, out var innerValid))
                    {
                        normalized = innerValid;
                        return true;
                    }
                }
            }

            normalized = json;
            return true;
        }
        catch (JsonException)
        {
            normalized = string.Empty;
            return false;
        }
    }

    private static bool TryParseValidJsonDirect(string json, out string valid)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            valid = json;
            return doc.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
        }
        catch (JsonException)
        {
            valid = string.Empty;
            return false;
        }
    }

    private static string StripCodeFence(string text)
    {
        if (!text.StartsWith("```", StringComparison.Ordinal))
        {
            return text;
        }

        var firstNewline = text.IndexOf('\n', StringComparison.Ordinal);
        if (firstNewline < 0)
        {
            return text;
        }

        var inner = text[(firstNewline + 1)..];
        var lastFence = inner.LastIndexOf("```", StringComparison.Ordinal);
        if (lastFence >= 0)
        {
            inner = inner[..lastFence];
        }

        return inner.Trim();
    }

    private enum TokenKind
    {
        None,
        OpenBrace,
        OpenBracket,
        CloseDelimiter,
        Colon,
        Comma,
        Value
    }

    private static string RunRepairStateMachine(string input)
    {
        var sb = new StringBuilder(input.Length + 16);
        var stack = new Stack<char>();
        var lastToken = TokenKind.None;
        var expectKeyStack = new Stack<bool>();
        var i = 0;

        while (i < input.Length)
        {
            var ch = input[i];

            if (char.IsWhiteSpace(ch))
            {
                sb.Append(ch);
                i++;
                continue;
            }

            // Skip // line comments
            if (ch == '/' && i + 1 < input.Length && input[i + 1] == '/')
            {
                i += 2;
                while (i < input.Length && input[i] != '\n')
                {
                    i++;
                }
                continue;
            }

            // Skip /* block comments */
            if (ch == '/' && i + 1 < input.Length && input[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < input.Length && !(input[i] == '*' && input[i + 1] == '/'))
                {
                    i++;
                }
                i = Math.Min(input.Length, i + 2);
                continue;
            }

            if (ch == '{')
            {
                InsertMissingCommaIfNeeded(sb, lastToken);
                sb.Append('{');
                stack.Push('}');
                expectKeyStack.Push(true);
                lastToken = TokenKind.OpenBrace;
                i++;
                continue;
            }

            if (ch == '[')
            {
                InsertMissingCommaIfNeeded(sb, lastToken);
                sb.Append('[');
                stack.Push(']');
                expectKeyStack.Push(false);
                lastToken = TokenKind.OpenBracket;
                i++;
                continue;
            }

            if (ch == '}' || ch == ']')
            {
                if (lastToken == TokenKind.Comma)
                {
                    RemoveTrailingComma(sb);
                }
                else if (lastToken == TokenKind.Colon)
                {
                    sb.Append("null");
                }

                if (stack.Count > 0)
                {
                    var expected = stack.Pop();
                    if (expectKeyStack.Count > 0)
                    {
                        expectKeyStack.Pop();
                    }
                    sb.Append(expected);
                }

                lastToken = TokenKind.CloseDelimiter;
                i++;
                continue;
            }

            if (ch == ':')
            {
                sb.Append(':');
                if (expectKeyStack.Count > 0)
                {
                    expectKeyStack.Pop();
                    expectKeyStack.Push(false);
                }
                lastToken = TokenKind.Colon;
                i++;
                continue;
            }

            if (ch == ',')
            {
                // Ignore duplicate or leading commas
                if (lastToken is TokenKind.Comma or TokenKind.OpenBrace or TokenKind.OpenBracket or TokenKind.None)
                {
                    i++;
                    continue;
                }

                sb.Append(',');
                if (expectKeyStack.Count > 0)
                {
                    var inObject = stack.Count > 0 && stack.Peek() == '}';
                    expectKeyStack.Pop();
                    expectKeyStack.Push(inObject);
                }
                lastToken = TokenKind.Comma;
                i++;
                continue;
            }

            if (ch == '"' || ch == '\'')
            {
                InsertMissingCommaIfNeeded(sb, lastToken);
                var expectingKey = expectKeyStack.Count > 0 && expectKeyStack.Peek();
                i = ReadQuotedString(input, i, ch, expectingKey, sb);
                lastToken = TokenKind.Value;
                continue;
            }

            // Unquoted identifier, number, or keyword
            InsertMissingCommaIfNeeded(sb, lastToken);
            i = ReadUnquotedToken(input, i, expectKeyStack.Count > 0 && expectKeyStack.Peek(), sb);
            lastToken = TokenKind.Value;
        }

        // Clean trailing comma or dangling colon before closing open containers
        TrimTrailingIncompleteTokens(sb, ref lastToken);

        while (stack.Count > 0)
        {
            sb.Append(stack.Pop());
        }

        return sb.ToString();
    }

    private static void InsertMissingCommaIfNeeded(StringBuilder sb, TokenKind lastToken)
    {
        if (lastToken is TokenKind.Value or TokenKind.CloseDelimiter)
        {
            sb.Append(',');
        }
    }

    private static void RemoveTrailingComma(StringBuilder sb)
    {
        for (var idx = sb.Length - 1; idx >= 0; idx--)
        {
            if (char.IsWhiteSpace(sb[idx]))
            {
                continue;
            }
            if (sb[idx] == ',')
            {
                sb.Remove(idx, 1);
            }
            break;
        }
    }

    private static void TrimTrailingIncompleteTokens(StringBuilder sb, ref TokenKind lastToken)
    {
        if (lastToken == TokenKind.Comma)
        {
            RemoveTrailingComma(sb);
            lastToken = TokenKind.Value;
        }
        else if (lastToken == TokenKind.Colon)
        {
            sb.Append("null");
            lastToken = TokenKind.Value;
        }
    }

    private static int ReadQuotedString(string input, int startIdx, char quoteChar, bool expectingKey, StringBuilder sb)
    {
        sb.Append('"');
        var i = startIdx + 1;

        while (i < input.Length)
        {
            var c = input[i];

            if (c == '\\')
            {
                if (i + 1 < input.Length)
                {
                    var next = input[i + 1];
                    if (quoteChar == '\'' && next == '\'')
                    {
                        sb.Append('\'');
                        i += 2;
                        continue;
                    }

                    if (next is '"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't' or 'u')
                    {
                        sb.Append('\\');
                        sb.Append(next);
                        i += 2;
                        continue;
                    }

                    // Invalid escape sequence -> escape the backslash itself
                    sb.Append("\\\\");
                    i++;
                    continue;
                }

                sb.Append("\\\\");
                i++;
                continue;
            }

            if (c == quoteChar)
            {
                if (IsLikelyClosingQuote(input, i + 1, expectingKey))
                {
                    sb.Append('"');
                    return i + 1;
                }

                // Unescaped quote inside string value
                if (c == '"')
                {
                    sb.Append("\\\"");
                }
                else
                {
                    sb.Append(c);
                }
                i++;
                continue;
            }

            if (c == '"')
            {
                // Double quote inside a single-quoted string
                sb.Append("\\\"");
                i++;
                continue;
            }

            AppendEscapedChar(sb, c);
            i++;
        }

        // Unterminated string at EOF: close cleanly
        sb.Append('"');
        return i;
    }

    private static bool IsLikelyClosingQuote(string input, int nextIdx, bool expectingKey)
    {
        var j = nextIdx;
        while (j < input.Length && char.IsWhiteSpace(input[j]))
        {
            j++;
        }

        if (j >= input.Length)
        {
            return true;
        }

        var next = input[j];
        if (expectingKey)
        {
            return next == ':';
        }

        if (next is '}' or ']' or ':')
        {
            return true;
        }

        if (next == ',')
        {
            // Confirm structural comma by looking past whitespace after comma:
            // expect key quote/identifier, value start, or closing bracket.
            var k = j + 1;
            while (k < input.Length && char.IsWhiteSpace(input[k]))
            {
                k++;
            }

            if (k >= input.Length)
            {
                return true;
            }

            var afterComma = input[k];
            return afterComma is '"' or '\'' or '{' or '[' or '}' or ']' or '-' ||
                   char.IsLetterOrDigit(afterComma);
        }

        return false;
    }

    private static int ReadUnquotedToken(string input, int startIdx, bool expectingKey, StringBuilder sb)
    {
        var i = startIdx;
        while (i < input.Length)
        {
            var c = input[i];
            if (char.IsWhiteSpace(c) || c is ',' or '}' or ']' or ':' or '{' or '[' or '"' or '\'')
            {
                break;
            }
            i++;
        }

        var token = input[startIdx..i];
        if (!expectingKey)
        {
            if (string.Equals(token, "True", StringComparison.Ordinal) ||
                string.Equals(token, "true", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append("true");
                return i;
            }
            if (string.Equals(token, "False", StringComparison.Ordinal) ||
                string.Equals(token, "false", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append("false");
                return i;
            }
            if (string.Equals(token, "None", StringComparison.Ordinal) ||
                string.Equals(token, "null", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "undefined", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append("null");
                return i;
            }
            if (IsValidJsonNumber(token))
            {
                sb.Append(token);
                return i;
            }
        }

        sb.Append('"');
        foreach (var ch in token)
        {
            AppendEscapedChar(sb, ch);
        }
        sb.Append('"');
        return i;
    }

    private static bool IsValidJsonNumber(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        return decimal.TryParse(token, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);
    }

    private static void AppendEscapedChar(StringBuilder sb, char c)
    {
        switch (c)
        {
            case '\n':
                sb.Append("\\n");
                break;
            case '\r':
                sb.Append("\\r");
                break;
            case '\t':
                sb.Append("\\t");
                break;
            case '\b':
                sb.Append("\\b");
                break;
            case '\f':
                sb.Append("\\f");
                break;
            default:
                if (c < ' ')
                {
                    sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
                }
                else
                {
                    sb.Append(c);
                }
                break;
        }
    }
}
