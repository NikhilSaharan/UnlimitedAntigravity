using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ModelHub.Core;
using ModelHub.Gateway;
using ModelHub.Infrastructure;
using ModelHub.Providers;
using Xunit;

namespace ModelHub.IntegrationTests;

public sealed class ToolRescueAgentLoopIntegrationTests : IDisposable
{
    private readonly string _testDir;
    private readonly ModelHubDbContext _db;

    public ToolRescueAgentLoopIntegrationTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"modelhub_p7_int_{Guid.NewGuid()}");
        _db = new ModelHubDbContext(Path.Combine(_testDir, "modelhub.db"));
    }

    private static HttpClient CreateLoopbackClient(Uri baseUri) =>
        new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = baseUri };

    [Fact]
    public async Task TenTurnSyntheticAgentLoop_SurvivesForcedProviderSwitchesAndRescuedTools()
    {
        var turnIndex = 0;
        var observedHosts = new List<string>();
        string? turn3GroqBody = null;
        string? turn5MistralBody = null;
        string? turn7GoogleReinjectedBody = null;

        var handler = new FakeUpstreamHandler((req, reqBody) =>
        {
            var host = req.RequestUri!.Host;
            if (req.RequestUri.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
            {
                var modelId = host switch
                {
                    var h when h.Contains("googleapis", StringComparison.Ordinal) => "gemini-2.5-flash",
                    var h when h.Contains("groq", StringComparison.Ordinal) => "llama-3.3-70b",
                    var h when h.Contains("mistral", StringComparison.Ordinal) => "mistral-large-latest",
                    _ => "qwen-3-32b"
                };

                var body = $$"""
                {"data":[{"id":"{{modelId}}","context_length":131072,"supported_parameters":["tools"]}]}
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }

            turnIndex++;
            observedHosts.Add(host);

            if (turnIndex == 3)
            {
                turn3GroqBody = reqBody;
            }
            else if (turnIndex == 5)
            {
                turn5MistralBody = reqBody;
            }
            else if (turnIndex == 7)
            {
                turn7GoogleReinjectedBody = reqBody;
            }

            switch (turnIndex)
            {
                case 1:
                    // Google non-streaming with thought_signature
                    return JsonOk("""
                    {
                      "id": "g-1",
                      "model": "gemini-2.5-flash",
                      "choices": [{
                        "index": 0,
                        "message": {
                          "role": "assistant",
                          "content": null,
                          "reasoning_content": "gemini internal thought",
                          "tool_calls": [{
                            "id": "call_g1",
                            "type": "function",
                            "function": { "name": "read_file", "arguments": "{\"path\":\"README.md\"}" },
                            "extra_content": { "google": { "thought_signature": "sig_g1" } }
                          }]
                        },
                        "finish_reason": "tool_calls"
                      }]
                    }
                    """);

                case 2:
                    // Google streaming SSE with thought_signature
                    return SseOk(
                        "data: {\"id\":\"g-2\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"tool_calls\":[{\"index\":0,\"id\":\"call_g2\",\"type\":\"function\",\"function\":{\"name\":\"grep\",\"arguments\":\"{\\\"pattern\\\":\\\"ModelHub\\\"}\"},\"extra_content\":{\"google\":{\"thought_signature\":\"sig_g2\"}}}]}}]}\n\n" +
                        "data: {\"id\":\"g-2\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                        "data: [DONE]\n\n");

                case 3:
                    // Groq non-streaming: <think> + malformed <tool_call> XML
                    return JsonOk("""
                    {
                      "id": "q-3",
                      "model": "llama-3.3-70b",
                      "choices": [{
                        "index": 0,
                        "message": {
                          "role": "assistant",
                          "content": "<think>Checking files with groq</think>\n<tool_call>{\"name\": \"read_file\", \"arguments\": {'path': 'src/App.cs',}}</tool_call>"
                        },
                        "finish_reason": "stop"
                      }]
                    }
                    """);

                case 4:
                    // Groq streaming SSE: split <think> + <tool_call>
                    return SseOk(
                        "data: {\"id\":\"q-4\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"<th\"}}]}\n\n" +
                        "data: {\"id\":\"q-4\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ink>groq stream thought</th\"}}]}\n\n" +
                        "data: {\"id\":\"q-4\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ink><tool_call>{\\\"name\\\":\\\"grep\\\",\\\"arguments\\\":{\\\"pattern\\\":\\\"TODO\\\"}}</tool_call>\"}}]}\n\n" +
                        "data: {\"id\":\"q-4\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                        "data: [DONE]\n\n");

                case 5:
                    // Mistral non-streaming: <function=...> XML tag + trailing comma
                    return JsonOk("""
                    {
                      "id": "m-5",
                      "model": "mistral-large-latest",
                      "choices": [{
                        "index": 0,
                        "message": {
                          "role": "assistant",
                          "content": "<function=edit_file>{\"path\": \"src/App.cs\", \"line\": 10,}</function>"
                        },
                        "finish_reason": "stop"
                      }]
                    }
                    """);

                case 6:
                    // Mistral non-streaming: native tool_calls with malformed Python/single-quoted args
                    return JsonOk("""
                    {
                      "id": "m-6",
                      "model": "mistral-large-latest",
                      "choices": [{
                        "index": 0,
                        "message": {
                          "role": "assistant",
                          "content": null,
                          "tool_calls": [{
                            "id": "call_m6",
                            "type": "function",
                            "function": { "name": "edit_file", "arguments": "{'path': 'src/Helper.cs', 'apply': True,}" }
                          }]
                        },
                        "finish_reason": "tool_calls"
                      }]
                    }
                    """);

                case 7:
                    // Switched BACK to Google: returns next tool call
                    return JsonOk("""
                    {
                      "id": "g-7",
                      "model": "gemini-2.5-flash",
                      "choices": [{
                        "index": 0,
                        "message": {
                          "role": "assistant",
                          "content": null,
                          "tool_calls": [{
                            "id": "call_g7",
                            "type": "function",
                            "function": { "name": "read_file", "arguments": "{\"path\":\"tests/Run.cs\"}" },
                            "extra_content": { "google": { "thought_signature": "sig_g7" } }
                          }]
                        },
                        "finish_reason": "tool_calls"
                      }]
                    }
                    """);

                case 8:
                    // Cerebras non-streaming: DeepSeek tool tag
                    return JsonOk("""
                    {
                      "id": "c-8",
                      "model": "qwen-3-32b",
                      "choices": [{
                        "index": 0,
                        "message": {
                          "role": "assistant",
                          "content": "<｜tool▁calls▁begin｜><｜tool▁call▁begin｜>function<｜tool▁sep｜>run_tests\n{\"filter\":\"All\"}<｜tool▁call▁end｜><｜tool▁calls▁end｜>"
                        },
                        "finish_reason": "stop"
                      }]
                    }
                    """);

                case 9:
                    // Cerebras streaming SSE: fenced JSON block
                    return SseOk(
                        "data: {\"id\":\"c-9\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"```json\\n{\\\"name\\\":\\\"read_file\\\",\\\"arguments\\\":{\\\"path\\\":\\\"summary.md\\\"}}\\n```\"}}]}\n\n" +
                        "data: {\"id\":\"c-9\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                        "data: [DONE]\n\n");

                default:
                    // Turn 10 final assistant summary
                    return JsonOk("""
                    {
                      "id": "done-10",
                      "model": "qwen-3-32b",
                      "choices": [{
                        "index": 0,
                        "message": {
                          "role": "assistant",
                          "content": "Completed all 10 agent steps successfully."
                        },
                        "finish_reason": "stop"
                      }]
                    }
                    """);
            }
        });

        var registry = ProviderRegistry.CreateDefault(handler);
        var discovery = new ModelDiscoveryService(_db, registry.All);
        await discovery.AddAndVerifyCredentialAsync("google", "Google", "AIzaFakeKey0000000000000000000000000");
        await discovery.AddAndVerifyCredentialAsync("groq", "Groq", "gsk_fake_0000000000000000000000000");
        await discovery.AddAndVerifyCredentialAsync("mistral", "Mistral", "msk_fake_0000000000000000000000000");
        await discovery.AddAndVerifyCredentialAsync("cerebras", "Cerebras", "csk_fake_0000000000000000000000000");

        var googleCredId = _db.GetCredentials("google").Single().Id;
        var groqCredId = _db.GetCredentials("groq").Single().Id;
        var mistralCredId = _db.GetCredentials("mistral").Single().Id;

        // Ensure all catalog models support tools
        _db.UpsertModel(new ModelRecord { Provider = "google", ModelId = "gemini-2.5-flash", DisplayName = "Gemini", ContextLength = 131072, SupportsTools = true, Enabled = true, Rank = 95, LastSeen = DateTime.UtcNow });
        _db.UpsertModel(new ModelRecord { Provider = "groq", ModelId = "llama-3.3-70b", DisplayName = "Llama", ContextLength = 131072, SupportsTools = true, Enabled = true, Rank = 80, LastSeen = DateTime.UtcNow });
        _db.UpsertModel(new ModelRecord { Provider = "mistral", ModelId = "mistral-large-latest", DisplayName = "Mistral", ContextLength = 131072, SupportsTools = true, Enabled = true, Rank = 70, LastSeen = DateTime.UtcNow });
        _db.UpsertModel(new ModelRecord { Provider = "cerebras", ModelId = "qwen-3-32b", DisplayName = "Qwen", ContextLength = 131072, SupportsTools = true, Enabled = true, Rank = 60, LastSeen = DateTime.UtcNow });

        await using var gateway = new GatewayHost(_db, registry.All, discovery, new GatewayOptions { Port = 0 });
        await gateway.StartAsync();

        var localKey = _db.EnsureLocalApiKey();
        using var client = CreateLoopbackClient(gateway.BaseUri);

        var toolsNode = JsonNode.Parse("""
        [
          {"type":"function","function":{"name":"read_file","parameters":{"type":"object"}}},
          {"type":"function","function":{"name":"grep","parameters":{"type":"object"}}},
          {"type":"function","function":{"name":"edit_file","parameters":{"type":"object"}}},
          {"type":"function","function":{"name":"run_tests","parameters":{"type":"object"}}}
        ]
        """)!.AsArray();

        var messages = new JsonArray
        {
            new JsonObject { ["role"] = "user", ["content"] = "Inspect and fix repository." }
        };

        // Turn 1: Google non-stream
        var t1Msg = await SendNonStreamTurnAsync(client, localKey, messages, toolsNode);
        Assert.Equal("call_g1", t1Msg["tool_calls"]![0]!["id"]!.GetValue<string>());
        messages.Add(StripExtraContentFromClientHistory(t1Msg));
        messages.Add(ToolResult("call_g1", "readme ok"));

        // Turn 2: Google stream SSE (thought_signature cached from SSE delta)
        var t2 = await SendStreamTurnAsync(client, localKey, messages, toolsNode);
        Assert.Equal("call_g2", t2.ToolCalls[0].Id);
        messages.Add(new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = null,
            ["tool_calls"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = t2.ToolCalls[0].Id,
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = t2.ToolCalls[0].Name,
                        ["arguments"] = t2.ToolCalls[0].Arguments
                    }
                }
            }
        });
        messages.Add(ToolResult("call_g2", "grep matches"));

        // Force provider switch: cool down Google -> switches to Groq
        _db.SetCooldown(googleCredId, "gemini-2.5-flash", 600, "forced_switch");

        // Turn 3: Groq non-stream rescues <think> + <tool_call> + fixes JSON quotes
        var t3Msg = await SendNonStreamTurnAsync(client, localKey, messages, toolsNode);
        Assert.Equal("Checking files with groq", t3Msg["reasoning_content"]?.GetValue<string>());
        Assert.Equal("read_file", t3Msg["tool_calls"]![0]!["function"]!["name"]!.GetValue<string>());
        AssertValidJson(t3Msg["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>());
        messages.Add(t3Msg.DeepClone());
        messages.Add(ToolResult(t3Msg["tool_calls"]![0]!["id"]!.GetValue<string>(), "App.cs contents"));

        // Turn 4: Groq stream rescues split <think> + <tool_call>
        var t4 = await SendStreamTurnAsync(client, localKey, messages, toolsNode);
        Assert.Equal("groq stream thought", t4.Reasoning);
        Assert.Single(t4.ToolCalls);
        Assert.Equal("grep", t4.ToolCalls[0].Name);
        messages.Add(AssistantFromStream(t4.ToolCalls[0]));
        messages.Add(ToolResult(t4.ToolCalls[0].Id, "todo found"));

        // Force switch: cool down Groq -> switches to Mistral
        _db.SetCooldown(groqCredId, "llama-3.3-70b", 600, "forced_switch");

        // Turn 5: Mistral non-stream rescues <function=edit_file>
        var t5Msg = await SendNonStreamTurnAsync(client, localKey, messages, toolsNode);
        Assert.Equal("edit_file", t5Msg["tool_calls"]![0]!["function"]!["name"]!.GetValue<string>());
        AssertValidJson(t5Msg["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>());
        messages.Add(t5Msg.DeepClone());
        messages.Add(ToolResult(t5Msg["tool_calls"]![0]!["id"]!.GetValue<string>(), "edited"));

        // Turn 6: Mistral native tool call with malformed JSON arguments repaired
        var t6Msg = await SendNonStreamTurnAsync(client, localKey, messages, toolsNode);
        var repairedT6Args = t6Msg["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>();
        AssertValidJson(repairedT6Args);
        using (var doc = JsonDocument.Parse(repairedT6Args))
        {
            Assert.True(doc.RootElement.GetProperty("apply").GetBoolean());
        }
        messages.Add(t6Msg.DeepClone());
        messages.Add(ToolResult("call_m6", "helper edited"));

        // Force switch BACK to Google: clear Google cooldown & cool down Mistral
        _db.ClearCooldown(googleCredId, "gemini-2.5-flash");
        _db.SetCooldown(mistralCredId, "mistral-large-latest", 600, "forced_switch");

        // Turn 7: Google re-injects BOTH sig_g1 (non-stream) and sig_g2 (streamed) even though client omitted extra_content!
        var t7Msg = await SendNonStreamTurnAsync(client, localKey, messages, toolsNode);
        Assert.Equal("call_g7", t7Msg["tool_calls"]![0]!["id"]!.GetValue<string>());
        messages.Add(t7Msg.DeepClone());
        messages.Add(ToolResult("call_g7", "run.cs ok"));

        // Force switch to Cerebras: cool down Google again
        _db.SetCooldown(googleCredId, "gemini-2.5-flash", 600, "forced_switch");

        // Turn 8: Cerebras DeepSeek format rescued
        var t8Msg = await SendNonStreamTurnAsync(client, localKey, messages, toolsNode);
        Assert.Equal("run_tests", t8Msg["tool_calls"]![0]!["function"]!["name"]!.GetValue<string>());
        messages.Add(t8Msg.DeepClone());
        messages.Add(ToolResult(t8Msg["tool_calls"]![0]!["id"]!.GetValue<string>(), "tests pass"));

        // Turn 9: Cerebras streaming fenced JSON rescued
        var t9 = await SendStreamTurnAsync(client, localKey, messages, toolsNode);
        Assert.Single(t9.ToolCalls);
        Assert.Equal("read_file", t9.ToolCalls[0].Name);
        Assert.Equal("tool_calls", t9.FinishReason);
        messages.Add(AssistantFromStream(t9.ToolCalls[0]));
        messages.Add(ToolResult(t9.ToolCalls[0].Id, "summary ready"));

        // Turn 10: Final completion
        var t10Msg = await SendNonStreamTurnAsync(client, localKey, messages, toolsNode);
        Assert.Equal("Completed all 10 agent steps successfully.", t10Msg["content"]!.GetValue<string>());

        // Assertions on cross-provider sanitization and Gemini signature re-injection
        Assert.Equal(10, turnIndex);
        Assert.NotNull(turn3GroqBody);
        Assert.DoesNotContain("reasoning_content", turn3GroqBody, StringComparison.Ordinal);
        Assert.DoesNotContain("extra_content", turn3GroqBody, StringComparison.Ordinal);

        Assert.NotNull(turn5MistralBody);
        Assert.DoesNotContain("reasoning_content", turn5MistralBody, StringComparison.Ordinal);
        Assert.DoesNotContain("extra_content", turn5MistralBody, StringComparison.Ordinal);

        Assert.NotNull(turn7GoogleReinjectedBody);
        Assert.Contains("sig_g1", turn7GoogleReinjectedBody, StringComparison.Ordinal);
        Assert.Contains("sig_g2", turn7GoogleReinjectedBody, StringComparison.Ordinal);
    }

    private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage SseOk(string sse) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
    };

    private static JsonObject StripExtraContentFromClientHistory(JsonObject msg)
    {
        var clone = msg.DeepClone().AsObject();
        if (clone["tool_calls"] is JsonArray tcs)
        {
            foreach (var tc in tcs)
            {
                if (tc is JsonObject obj)
                {
                    obj.Remove("extra_content");
                }
            }
        }
        return clone;
    }

    private static JsonObject ToolResult(string toolCallId, string content) => new()
    {
        ["role"] = "tool",
        ["tool_call_id"] = toolCallId,
        ["content"] = content
    };

    private static JsonObject AssistantFromStream(ToolCallInfo tc) => new()
    {
        ["role"] = "assistant",
        ["content"] = null,
        ["tool_calls"] = new JsonArray
        {
            new JsonObject
            {
                ["id"] = tc.Id,
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = tc.Name,
                    ["arguments"] = tc.Arguments
                }
            }
        }
    };

    private static async Task<JsonObject> SendNonStreamTurnAsync(
        HttpClient client,
        string apiKey,
        JsonArray messages,
        JsonArray tools)
    {
        var payload = new JsonObject
        {
            ["model"] = "auto",
            ["stream"] = false,
            ["messages"] = messages.DeepClone(),
            ["tools"] = tools.DeepClone()
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var resp = await client.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var root = JsonNode.Parse(body)!.AsObject();
        return root["choices"]![0]!["message"]!.AsObject();
    }

    private static async Task<(string Reasoning, List<ToolCallInfo> ToolCalls, string? FinishReason)> SendStreamTurnAsync(
        HttpClient client,
        string apiKey,
        JsonArray messages,
        JsonArray tools)
    {
        var payload = new JsonObject
        {
            ["model"] = "auto",
            ["stream"] = true,
            ["messages"] = messages.DeepClone(),
            ["tools"] = tools.DeepClone()
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var resp = await client.SendAsync(req);
        var sseText = await resp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var reasoning = new StringBuilder();
        var calls = new List<ToolCallInfo>();
        string? finishReason = null;

        foreach (var line in sseText.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("data: ", StringComparison.Ordinal))
            {
                continue;
            }
            var data = trimmed[6..];
            if (data == "[DONE]")
            {
                continue;
            }

            using var doc = JsonDocument.Parse(data);
            var choice = doc.RootElement.GetProperty("choices")[0];
            if (choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
            {
                finishReason = fr.GetString();
            }
            var delta = choice.GetProperty("delta");
            if (delta.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String)
            {
                reasoning.Append(rc.GetString());
            }
            if (delta.TryGetProperty("tool_calls", out var tcArr) && tcArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var tc in tcArr.EnumerateArray())
                {
                    var fn = tc.GetProperty("function");
                    calls.Add(new ToolCallInfo
                    {
                        Id = tc.GetProperty("id").GetString() ?? string.Empty,
                        Name = fn.GetProperty("name").GetString() ?? string.Empty,
                        Arguments = fn.GetProperty("arguments").GetString() ?? "{}"
                    });
                }
            }
        }

        return (reasoning.ToString(), calls, finishReason);
    }

    private static void AssertValidJson(string json)
    {
        using var _ = JsonDocument.Parse(json);
    }

    [Fact]
    public void StreamingResponseTransformer_HandlesSplitThinkAndToolCallChunks_AndNormalFences()
    {
        var toolsElem = JsonElement.Parse(
            "[{\"type\":\"function\",\"function\":{\"name\":\"read_file\",\"parameters\":{\"type\":\"object\"}}}]");
        var req = new ChatRequest
        {
            Model = "auto",
            Tools = new[] { toolsElem[0] }
        };
        var transformer = new StreamingResponseTransformer(req, "test-model");

        var rawChunks = new[]
        {
            "{\"id\":\"c1\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"<th\"}}]}",
            "{\"id\":\"c1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ink>step 1 \"}}]}",
            "{\"id\":\"c1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"step 2</th\"}}]}",
            "{\"id\":\"c1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ink>```json\\n{\\\"k\\\": 1}\\n```<tool\"}}]}",
            "{\"id\":\"c1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"_call>{\\\"name\\\":\\\"read_file\\\",\\\"arguments\\\":{'path':'app.cs',}}\"}}]}",
            "{\"id\":\"c1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"</tool_call>\"},\"finish_reason\":\"stop\"}]}"
        };

        var emitted = new List<string>();
        foreach (var raw in rawChunks)
        {
            emitted.AddRange(transformer.ProcessJsonFrame(raw));
        }
        emitted.AddRange(transformer.FlushRemaining());

        var reasoning = string.Empty;
        var normalContent = string.Empty;
        var toolNames = new List<string>();
        var toolArgs = new List<string>();
        string? finalFinish = null;

        foreach (var frame in emitted)
        {
            using var doc = JsonDocument.Parse(frame);
            var choice = doc.RootElement.GetProperty("choices")[0];
            if (choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
            {
                finalFinish = fr.GetString();
            }

            var delta = choice.GetProperty("delta");
            if (delta.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String)
            {
                reasoning += rc.GetString();
            }
            if (delta.TryGetProperty("content", out var ct) && ct.ValueKind == JsonValueKind.String)
            {
                normalContent += ct.GetString();
            }
            if (delta.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
            {
                foreach (var tc in tcs.EnumerateArray())
                {
                    var fn = tc.GetProperty("function");
                    toolNames.Add(fn.GetProperty("name").GetString()!);
                    toolArgs.Add(fn.GetProperty("arguments").GetString()!);
                }
            }
        }

        Assert.Equal("step 1 step 2", reasoning);
        Assert.Equal("```json\n{\"k\": 1}\n```", normalContent);
        Assert.Single(toolNames);
        Assert.Equal("read_file", toolNames[0]);
        using var argDoc = JsonDocument.Parse(toolArgs[0]);
        Assert.Equal("app.cs", argDoc.RootElement.GetProperty("path").GetString());
        Assert.Equal("tool_calls", finalFinish);
    }

    public void Dispose()
    {
        _db.Dispose();
        if (Directory.Exists(_testDir))
        {
            try { Directory.Delete(_testDir, recursive: true); } catch { }
        }
    }
}
