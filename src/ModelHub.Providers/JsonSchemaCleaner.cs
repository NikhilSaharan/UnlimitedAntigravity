using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModelHub.Providers;

/// <summary>
/// Strips JSON Schema keywords unsupported by Gemini's OpenAI-compatible tool definitions.
/// </summary>
public static class JsonSchemaCleaner
{
    private static readonly HashSet<string> UnsupportedKeywords = new(StringComparer.Ordinal)
    {
        "$schema",
        "$id",
        "$ref",
        "$defs",
        "definitions",
        "additionalProperties",
        "default",
        "exclusiveMinimum",
        "exclusiveMaximum",
        "propertyNames",
        "patternProperties",
        "examples",
        "const",
        "minLength",
        "maxLength",
        "multipleOf",
        "contentEncoding",
        "contentMediaType"
    };

    public static JsonNode? StripUnsupportedKeywords(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonObject obj)
        {
            var cleaned = new JsonObject();
            foreach (var kvp in obj)
            {
                if (UnsupportedKeywords.Contains(kvp.Key))
                {
                    continue;
                }

                cleaned[kvp.Key] = StripUnsupportedKeywords(kvp.Value);
            }
            return cleaned;
        }

        if (node is JsonArray arr)
        {
            var cleaned = new JsonArray();
            foreach (var item in arr)
            {
                cleaned.Add(StripUnsupportedKeywords(item));
            }
            return cleaned;
        }

        return node.DeepClone();
    }

    public static JsonElement StripUnsupportedKeywords(JsonElement element)
    {
        var node = JsonNode.Parse(element.GetRawText());
        var cleaned = StripUnsupportedKeywords(node);
        return JsonSerializer.SerializeToElement(cleaned);
    }
}
