using System;
using System.Text.Json;
using ModelHub.Core;
using Xunit;

namespace ModelHub.UnitTests;

public sealed class ToolRescueAndJsonRepairTests
{
    private static readonly JsonElement SampleToolsElement = JsonElement.Parse(
        """
        [
          {"type":"function","function":{"name":"read_file","parameters":{"type":"object"}}},
          {"type":"function","function":{"name":"write_file","parameters":{"type":"object"}}},
          {"type":"function","function":{"name":"grep","parameters":{"type":"object"}}},
          {"type":"function","function":{"name":"run_cmd","parameters":{"type":"object"}}}
        ]
        """);

    private static ChatRequest BuildRequestWithTools() => new()
    {
        Model = "auto",
        Tools = new[]
        {
            SampleToolsElement[0],
            SampleToolsElement[1],
            SampleToolsElement[2],
            SampleToolsElement[3]
        }
    };

    [Fact]
    public void JsonRepair_FixesMalformedPatterns()
    {
        // Trailing commas
        AssertValidJson(
            JsonRepair.RepairOrEmptyObject("{\"path\": \"a.cs\", \"lines\": [1, 2,],}"),
            root => Assert.Equal("a.cs", root.GetProperty("path").GetString()));

        // Single quotes
        AssertValidJson(
            JsonRepair.RepairOrEmptyObject("{'path': 'it\\'s fine', 'count': 3}"),
            root =>
            {
                Assert.Equal("it's fine", root.GetProperty("path").GetString());
                Assert.Equal(3, root.GetProperty("count").GetInt32());
            });

        // Unquoted keys + Python literals
        AssertValidJson(
            JsonRepair.RepairOrEmptyObject("{path: \"foo.txt\", recursive: True, dry_run: False, extra: None}"),
            root =>
            {
                Assert.Equal("foo.txt", root.GetProperty("path").GetString());
                Assert.True(root.GetProperty("recursive").GetBoolean());
                Assert.False(root.GetProperty("dry_run").GetBoolean());
                Assert.Equal(JsonValueKind.Null, root.GetProperty("extra").ValueKind);
            });

        // Truncated missing closing brackets/braces
        AssertValidJson(
            JsonRepair.RepairOrEmptyObject("{\"path\": \"a.cs\", \"tags\": [\"x\", \"y\""),
            root => Assert.Equal(2, root.GetProperty("tags").GetArrayLength()));

        // Double-encoded JSON string
        AssertValidJson(
            JsonRepair.RepairOrEmptyObject("\"{\\\"path\\\": \\\"test.cs\\\"}\""),
            root => Assert.Equal("test.cs", root.GetProperty("path").GetString()));

        // Unescaped quotes & raw newlines inside string values
        AssertValidJson(
            JsonRepair.RepairOrEmptyObject("{\"cmd\": \"echo \"hello\"\nworld\"}"),
            root => Assert.Contains("hello", root.GetProperty("cmd").GetString(), StringComparison.Ordinal));
    }

    [Fact]
    public void ToolRescue_ParsesAllSupportedFormats()
    {
        var req = BuildRequestWithTools();

        // 1. <tool_call> XML wrapper with single quotes & trailing comma
        var r1 = ToolRescueEngine.ProcessResponse(req, new UpstreamResponse
        {
            Content = "<tool_call>{\"name\": \"read_file\", \"arguments\": {'path': 'Program.cs',}}</tool_call>",
            FinishReason = "stop"
        });
        Assert.NotNull(r1.ToolCalls);
        Assert.Single(r1.ToolCalls);
        Assert.Equal("read_file", r1.ToolCalls[0].Name);
        Assert.Equal("tool_calls", r1.FinishReason);
        Assert.Null(r1.Content);
        AssertValidJson(r1.ToolCalls[0].Arguments, el => Assert.Equal("Program.cs", el.GetProperty("path").GetString()));

        // 2. <function=name>...</function>
        var r2 = ToolRescueEngine.ProcessResponse(req, new UpstreamResponse
        {
            Content = "<function=write_file>{\"path\": \"out.txt\", \"content\": \"ok\"}</function>"
        });
        Assert.NotNull(r2.ToolCalls);
        Assert.Single(r2.ToolCalls);
        Assert.Equal("write_file", r2.ToolCalls[0].Name);

        // 3. <function=name><parameter=k>v</parameter></function> (Qwen XML parameters)
        var r3 = ToolRescueEngine.ProcessResponse(req, new UpstreamResponse
        {
            Content = "<tool_call><function=grep><parameter=pattern>TODO</parameter><parameter=max_results>5</parameter></function></tool_call>"
        });
        Assert.NotNull(r3.ToolCalls);
        Assert.Single(r3.ToolCalls);
        Assert.Equal("grep", r3.ToolCalls[0].Name);
        AssertValidJson(r3.ToolCalls[0].Arguments, el =>
        {
            Assert.Equal("TODO", el.GetProperty("pattern").GetString());
            Assert.Equal(5, el.GetProperty("max_results").GetInt64());
        });

        // 4. DeepSeek marker format
        var r4 = ToolRescueEngine.ProcessResponse(req, new UpstreamResponse
        {
            Content = "<｜tool▁calls▁begin｜><｜tool▁call▁begin｜>function<｜tool▁sep｜>run_cmd\n```json\n{\"command\": \"dotnet --version\"}\n```<｜tool▁call▁end｜><｜tool▁calls▁end｜>"
        });
        Assert.NotNull(r4.ToolCalls);
        Assert.Single(r4.ToolCalls);
        Assert.Equal("run_cmd", r4.ToolCalls[0].Name);

        // 5. Kimi marker format
        var r5 = ToolRescueEngine.ProcessResponse(req, new UpstreamResponse
        {
            Content = "<|tool_calls_section_begin|><|tool_call_begin|>functions.read_file:0<|tool_call_argument_begin|>{\"path\":\"README.md\"}<|tool_call_end|><|tool_calls_section_end|>"
        });
        Assert.NotNull(r5.ToolCalls);
        Assert.Single(r5.ToolCalls);
        Assert.Equal("read_file", r5.ToolCalls[0].Name);

        // 6. Fenced JSON block
        var r6 = ToolRescueEngine.ProcessResponse(req, new UpstreamResponse
        {
            Content = "Sure, reading now:\n```json\n{\"name\": \"read_file\", \"arguments\": {\"path\": \"app.json\"}}\n```"
        });
        Assert.NotNull(r6.ToolCalls);
        Assert.Single(r6.ToolCalls);
        Assert.Equal("read_file", r6.ToolCalls[0].Name);
        Assert.Equal("Sure, reading now:", r6.Content);
    }

    [Fact]
    public void ToolRescue_EnforcesToolWhitelist_IgnoresUnknownToolsAndNormalCodeBlocks()
    {
        var req = BuildRequestWithTools();

        var response = ToolRescueEngine.ProcessResponse(req, new UpstreamResponse
        {
            Content = "Example:\n```json\n{\"name\": \"not_registered_tool\", \"arguments\": {\"x\": 1}}\n```\n<tool_call>{\"name\": \"delete_everything\", \"arguments\": {}}</tool_call>",
            FinishReason = "stop"
        });

        Assert.Null(response.ToolCalls);
        Assert.Equal("stop", response.FinishReason);
        Assert.Contains("not_registered_tool", response.Content, StringComparison.Ordinal);
        Assert.Contains("delete_everything", response.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolRescue_ExtractsThinkTags_AndRepairsNativeToolCallArguments()
    {
        var req = BuildRequestWithTools();

        var res = ToolRescueEngine.ProcessResponse(req, new UpstreamResponse
        {
            Content = "<think>First check config.\nThen read file.</think>\n<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}}</tool_call>",
            FinishReason = "stop"
        });

        Assert.Equal("First check config.\nThen read file.", res.ReasoningContent);
        Assert.Null(res.Content);
        Assert.NotNull(res.ToolCalls);
        Assert.Single(res.ToolCalls);
        Assert.Equal("tool_calls", res.FinishReason);

        var nativeRes = ToolRescueEngine.ProcessResponse(req, new UpstreamResponse
        {
            Content = "<think>Thinking natively</think>Calling tool",
            ToolCalls = new[]
            {
                new ToolCallInfo { Id = "call_1", Name = "read_file", Arguments = "{'path': 'broken.json',}" }
            }
        });
        Assert.Equal("Thinking natively", nativeRes.ReasoningContent);
        Assert.Equal("Calling tool", nativeRes.Content);
        AssertValidJson(nativeRes.ToolCalls![0].Arguments, el => Assert.Equal("broken.json", el.GetProperty("path").GetString()));
    }

    private static void AssertValidJson(string json, Action<JsonElement> validate)
    {
        using var doc = JsonDocument.Parse(json);
        validate(doc.RootElement);
    }
}
