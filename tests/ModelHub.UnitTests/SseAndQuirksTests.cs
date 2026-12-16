using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelHub.Core;
using ModelHub.Providers;
using Xunit;

namespace ModelHub.UnitTests;

public class SseAndQuirksTests
{
    [Fact]
    public async Task SseParser_HandlesSplitChunks_Comments_MidStreamError_AndDone()
    {
        var rawSse =
            ": keep-alive\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"Hel\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"lo\"}}]}\n\n" +
            "data: {\"error\":{\"message\":\"upstream overloaded\",\"code\":\"overloaded\"}}\n\n" +
            "data: [DONE]\n\n";

        // Simulate split reads by feeding small chunks via a custom stream
        await using var stream = new ChunkedReadStream(Encoding.UTF8.GetBytes(rawSse), chunkSize: 7);
        var events = new List<SseEvent>();

        await foreach (var evt in SseParser.ParseAsync(stream))
        {
            events.Add(evt);
        }

        Assert.Equal(5, events.Count);
        Assert.True(events[0].IsComment);
        Assert.Equal("keep-alive", events[0].Data);

        Assert.False(events[1].IsError);
        Assert.False(events[2].IsError);

        Assert.True(events[3].IsError);
        Assert.Equal("upstream overloaded", events[3].ErrorMessage);
        Assert.Equal("overloaded", events[3].ErrorCode);

        Assert.True(events[4].IsDone);
    }

    [Fact]
    public void GoogleSchemaCleaner_StripsUnsupportedKeywordsRecursively()
    {
        var raw = JsonSerializer.Deserialize<JsonElement>(@"{
            ""$schema"": ""http://json-schema.org/draft-07/schema#"",
            ""type"": ""object"",
            ""additionalProperties"": false,
            ""properties"": {
                ""path"": {
                    ""type"": ""string"",
                    ""default"": ""."",
                    ""minLength"": 1
                }
            }
        }");

        var cleaned = JsonSchemaCleaner.StripUnsupportedKeywords(raw);
        var text = cleaned.GetRawText();

        Assert.DoesNotContain("$schema", text);
        Assert.DoesNotContain("additionalProperties", text);
        Assert.DoesNotContain("default", text);
        Assert.DoesNotContain("minLength", text);
        Assert.Contains("\"type\":\"object\"", text);
        Assert.Contains("\"path\"", text);
    }

    [Fact]
    public void ThoughtSignatureCache_CachesByIdAndNameArgs()
    {
        var cache = new ThoughtSignatureCache(TimeSpan.FromMinutes(30), 5000);
        cache.Set("call_123", "read_file", "{\"path\":\"a.txt\"}", "sig_abc");

        Assert.Equal("sig_abc", cache.TryGet("call_123", null, null));
        Assert.Equal("sig_abc", cache.TryGet(null, "read_file", "{\"path\":\"a.txt\"}"));
    }

    [Fact]
    public void UpstreamErrorMapper_RedactsKeysFromErrorMessages()
    {
        var raw = "Error with Bearer sk-or-v1-1234567890abcdef1234567890abcdef";
        var redacted = UpstreamErrorMapper.Redact(raw);

        Assert.DoesNotContain("sk-or-v1", redacted);
        Assert.Contains("[REDACTED", redacted);
    }

    private sealed class ChunkedReadStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _chunkSize;
        private int _pos;

        public ChunkedReadStream(byte[] data, int chunkSize)
        {
            _data = data;
            _chunkSize = chunkSize;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= _data.Length) return 0;
            var toCopy = Math.Min(Math.Min(count, _chunkSize), _data.Length - _pos);
            Array.Copy(_data, _pos, buffer, offset, toCopy);
            _pos += toCopy;
            return toCopy;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
