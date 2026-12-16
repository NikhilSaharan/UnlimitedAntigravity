using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

using System.Diagnostics.CodeAnalysis;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace ModelHub.Infrastructure;

/// <summary>
/// Logging configuration with strict secret redaction as per spec section 7.
/// </summary>
public static partial class LoggingConfig
{
    [GeneratedRegex(@"sk-[a-zA-Z0-9_-]{20,}")]
    private static partial Regex OpenAiKeyRegex();

    [GeneratedRegex(@"sk-or-[a-zA-Z0-9_-]{20,}")]
    private static partial Regex OpenRouterKeyRegex();

    [GeneratedRegex(@"xai-[a-zA-Z0-9_-]{20,}")]
    private static partial Regex XaiKeyRegex();

    [GeneratedRegex(@"gsk_[a-zA-Z0-9_-]{20,}")]
    private static partial Regex GroqKeyRegex();

    [GeneratedRegex(@"nvapi-[a-zA-Z0-9_-]{20,}")]
    private static partial Regex NvidiaKeyRegex();

    [GeneratedRegex(@"hf_[a-zA-Z0-9_-]{20,}")]
    private static partial Regex HfKeyRegex();

    [GeneratedRegex(@"eyJ[a-zA-Z0-9_-]+\.[a-zA-Z0-9_-]+\.[a-zA-Z0-9_-]+")]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"Authorization:\s*Bearer\s+[^\s]+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerHeaderRegex();

    [GeneratedRegex(@"x-goog-api-key:\s*[^\s]+", RegexOptions.IgnoreCase)]
    private static partial Regex GoogleHeaderRegex();

    [GeneratedRegex(@"AIza[0-9A-Za-z_-]{32,}")]
    private static partial Regex GoogleApiKeyRegex();

    [GeneratedRegex(@"csk-[a-zA-Z0-9]{24,}")]
    private static partial Regex CerebrasKeyRegex();

    [GeneratedRegex(@"([?&](?:key|api_key|token)=)[^&\s]+", RegexOptions.IgnoreCase)]
    private static partial Regex QuerySecretRegex();

    private static readonly Regex[] _secretPatterns =
    [
        OpenRouterKeyRegex(),
        OpenAiKeyRegex(),
        XaiKeyRegex(),
        GroqKeyRegex(),
        NvidiaKeyRegex(),
        HfKeyRegex(),
        GoogleApiKeyRegex(),
        CerebrasKeyRegex(),
        JwtRegex(),
        BearerHeaderRegex(),
        GoogleHeaderRegex()
    ];

    /// <summary>
    /// Create the configured logger with secret redaction.
    /// </summary>
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Serilog disposes IDisposable sinks when the returned ILogger is disposed.")]
    public static ILogger CreateLogger(string? logPath = null)
    {
        var innerConfig = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .Enrich.FromLogContext()
            .Enrich.WithProcessId()
            .Enrich.WithThreadId()
            .WriteTo.Console(
                outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}",
                formatProvider: CultureInfo.InvariantCulture);

        if (!string.IsNullOrEmpty(logPath))
        {
            var dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            innerConfig = innerConfig.WriteTo.File(
                logPath,
                rollingInterval: RollingInterval.Day,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}",
                restrictedToMinimumLevel: LogEventLevel.Information,
                formatProvider: CultureInfo.InvariantCulture);
        }

        var innerLogger = innerConfig.CreateLogger();

        // Use simple message-based redaction sink to avoid .NET 10 Serilog API mismatches
        // The custom sink approach causes CS0234/CS1503/CS0628/CS1503 errors
        // Instead, redact at the message level
        return new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(new SimpleRedactingSink(innerLogger))
            .CreateLogger();
    }

    /// <summary>
    /// Redact secrets from a message string.
    /// </summary>
    public static string Redact(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        var result = QuerySecretRegex().Replace(input, "$1[REDACTED]");
        foreach (var pattern in _secretPatterns)
        {
            result = pattern.Replace(result, "[REDACTED]");
        }
        return result;
    }

    /// <summary>
    /// Simple redacting sink that avoids .NET 10 Serilog API signature issues.
    /// Instead of constructing LogEvent with property dictionaries (which causes
    /// CS0234/CS1503/CS0628/CS1503 errors), it redacts the message template rendered text.
    /// </summary>
    internal sealed class SimpleRedactingSink : ILogEventSink, IDisposable
    {
        private readonly Logger _inner;

        public SimpleRedactingSink(Logger inner)
        {
            _inner = inner;
        }

        public void Emit(LogEvent logEvent)
        {
            ArgumentNullException.ThrowIfNull(logEvent);

            var rendered = logEvent.MessageTemplate.Render(logEvent.Properties, CultureInfo.InvariantCulture);
            var redactedMessage = Redact(rendered);
            var template = new MessageTemplate(new MessageTemplateToken[] { new TextToken(redactedMessage) });

            var redactedProps = new List<LogEventProperty>(logEvent.Properties.Count);
            foreach (var kvp in logEvent.Properties)
            {
                redactedProps.Add(new LogEventProperty(kvp.Key, RedactValue(kvp.Value)));
            }

            _inner.Write(new LogEvent(
                logEvent.Timestamp,
                logEvent.Level,
                logEvent.Exception,
                template,
                redactedProps));
        }

        private static LogEventPropertyValue RedactValue(LogEventPropertyValue value)
        {
            return value switch
            {
                ScalarValue { Value: string str } => new ScalarValue(Redact(str)),
                StructureValue structure => new StructureValue(
                    structure.Properties.Select(p => new LogEventProperty(p.Name, RedactValue(p.Value))),
                    structure.TypeTag),
                SequenceValue seq => new SequenceValue(seq.Elements.Select(RedactValue)),
                DictionaryValue dict => new DictionaryValue(
                    dict.Elements.Select(kvp => new KeyValuePair<ScalarValue, LogEventPropertyValue>(
                        kvp.Key.Value is string keyStr ? new ScalarValue(Redact(keyStr)) : kvp.Key,
                        RedactValue(kvp.Value)))),
                _ => value
            };
        }

        public void Dispose() => _inner.Dispose();
    }
}