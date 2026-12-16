# Phase 7: Tool Rescue & Agent Reliability Engine — Complete

## Implemented Components

1. **JSON Repair Parser** (`src/ModelHub.Core/JsonRepair.cs`)
   - State-machine repair for malformed LLM tool arguments: trailing commas, single-quoted strings/keys, unquoted object keys, Python literals (`True`, `False`, `None`), comments, raw newlines/unescaped quotes inside strings, double-encoded JSON strings, markdown code fences, and truncated missing closing brackets/braces.
   - Guarantees valid JSON output via `JsonRepair.RepairOrEmptyObject` and `JsonRepair.TryRepair`.

2. **Tool Rescue & Reasoning Extraction** (`src/ModelHub.Core/ToolRescueEngine.cs`)
   - Extracts `<think>...</think>` and `<thinking>...</thinking>` blocks into `ReasoningContent` without polluting visible content or tool calls.
   - Rescues text-embedded tool calls across `<tool_call>`, `<function=name>...</function>`, `<function name="...">`, Qwen `<parameter=...>` XML parameters, DeepSeek `<｜tool▁call▁begin｜>` markers, Kimi `<|tool_call_begin|>` markers, fenced JSON blocks, and bare JSON objects.
   - Enforces strict tool whitelist validation against the request's `tools` array (and respects `tool_choice: "none"`), leaving normal markdown code blocks and unknown tool names untouched.
   - Repairs malformed JSON arguments on both rescued and native `tool_calls`.

3. **Streaming SSE Transformer & Thought Signature Bridging** (`src/ModelHub.Gateway/StreamingResponseTransformer.cs`, `src/ModelHub.Gateway/ChatCompletionService.cs`)
   - Stateful chunk-by-chunk transformer handling split-token boundaries for `<think>`/`</think>` (streaming immediately into `delta.reasoning_content`), `<tool_call>`/`<function=...>`/fenced JSON (buffering only candidate tool spans and emitting structured `delta.tool_calls` with `finish_reason: "tool_calls"`), and non-whitelisted markdown preservation.
   - Captures `extra_content.google.thought_signature` from both streaming SSE deltas and non-streaming responses into `GoogleAiStudioProvider.ThoughtSignatures` (`ThoughtSignatureCache`).

4. **Cross-Provider History Sanitization** (`src/ModelHub.Providers/OpenAiCompatibleProviderBase.cs`, `StandardProviders.cs`, `NvidiaNimProvider.cs`, `CloudflareProvider.cs`)
   - Strips `extra_content` from assistant `tool_calls` for all non-Google providers (`StripExtraContentFromToolCalls`), while `GoogleAiStudioProvider` preserves and re-injects cached `thought_signature`s across provider switches.

## Verification

- `dotnet build src\ModelHub.sln --no-restore -m:1 --disable-build-servers`: `Build succeeded. 1 Warning(s), 0 Error(s)` (`NU1903` advisory on `ModelHub.App.csproj`).
- `XunitRunner.exe` (`0 Warning(s), 0 Error(s)`):
  - `ModelHub.UnitTests`: `79 passed, 0 failed`
  - `ModelHub.IntegrationTests`: `34 passed, 0 failed` (including `TenTurnSyntheticAgentLoop_SurvivesForcedProviderSwitchesAndRescuedTools`)
  - **TOTAL**: `113 passed, 0 failed`
