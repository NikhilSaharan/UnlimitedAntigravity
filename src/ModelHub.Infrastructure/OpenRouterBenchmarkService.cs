using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelHub.Core;
using Serilog;

namespace ModelHub.Infrastructure;

public sealed record OpenRouterBenchmarkEntry(
    int IntelligenceScore,
    bool SupportsTools,
    bool SupportsVision,
    string Source);

/// <summary>
/// Fetches and caches public model benchmark rankings (Artificial Analysis Intelligence Index,
/// Design Arena ELO, tool &amp; vision capabilities) from OpenRouter's unauthenticated /api/v1/models
/// catalog so any discovered model across Google, Groq, Cerebras, Nvidia NIM, Vercel, or OpenRouter
/// automatically receives accurate initial Intelligence, capability flags, and ranking.
/// </summary>
public sealed class OpenRouterBenchmarkService : IDisposable
{
    private static readonly Uri OpenRouterModelsUri = new("https://openrouter.ai/api/v1/models");
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);

    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly bool _enableNetworkFetch;
    private readonly SemaphoreSlim _fetchLock = new(1, 1);

    private Dictionary<string, OpenRouterBenchmarkEntry> _cache = BuildBuiltInSeed();
    private DateTime _lastFetchedUtc = DateTime.MinValue;

    public OpenRouterBenchmarkService(HttpMessageHandler? handler = null, bool enableNetworkFetch = true)
    {
        _enableNetworkFetch = enableNetworkFetch;
        if (handler is not null)
        {
            _http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(8) };
            _ownsClient = true;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            _ownsClient = true;
        }
    }

    public async Task<IReadOnlyList<ModelInfo>> EnrichBatchAsync(
        IEnumerable<ModelInfo> models,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(models);
        var map = await GetBenchmarksAsync(forceRefresh: false, ct).ConfigureAwait(false);
        var result = new List<ModelInfo>();
        foreach (var m in models)
        {
            result.Add(ApplyBenchmark(m, map));
        }
        return result;
    }

    public async Task<(int UpdatedCount, int CatalogSize)> SyncDatabaseRanksAsync(
        ModelHubDbContext db,
        bool forceRefresh = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var map = await GetBenchmarksAsync(forceRefresh: forceRefresh, ct).ConfigureAwait(false);
        var allModels = db.GetModels();
        var updated = 0;

        foreach (var rec in allModels)
        {
            if (TryMatch(rec.ModelId, map, out var entry) && entry.IntelligenceScore > 0)
            {
                if (rec.Rank != entry.IntelligenceScore)
                {
                    db.SetModelRank(rec.Provider, rec.ModelId, entry.IntelligenceScore);
                    updated++;
                }
            }
        }

        return (updated, map.Count);
    }

    public async Task<IReadOnlyDictionary<string, OpenRouterBenchmarkEntry>> GetBenchmarksAsync(
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (!_enableNetworkFetch)
        {
            return _cache;
        }

        if (!forceRefresh && DateTime.UtcNow - _lastFetchedUtc < CacheTtl && _cache.Count > 30)
        {
            return _cache;
        }

        await _fetchLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && DateTime.UtcNow - _lastFetchedUtc < CacheTtl && _cache.Count > 30)
            {
                return _cache;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, OpenRouterModelsUri);
            req.Headers.TryAddWithoutValidation("User-Agent", "ModelHub/1.0");

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Warning("OpenRouter benchmark fetch returned HTTP {StatusCode}; keeping cached catalog", (int)resp.StatusCode);
                return _cache;
            }

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = ParseOpenRouterCatalog(json);
            if (parsed.Count > 0)
            {
                _cache = parsed;
                _lastFetchedUtc = DateTime.UtcNow;
                Log.Information("Synced {Count} model benchmarks from OpenRouter catalog", parsed.Count);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Log.Warning("OpenRouter benchmark fetch failed ({Message}); using built-in/cached rankings", ex.Message);
        }
        finally
        {
            _fetchLock.Release();
        }

        return _cache;
    }

    public static ModelInfo ApplyBenchmark(
        ModelInfo model,
        IReadOnlyDictionary<string, OpenRouterBenchmarkEntry> map)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(map);

        if (!TryMatch(model.ModelId, map, out var entry))
        {
            return model;
        }

        var rank = entry.IntelligenceScore > 0 ? entry.IntelligenceScore : model.Rank;
        return model with
        {
            Rank = rank,
            SupportsTools = model.SupportsTools || entry.SupportsTools,
            SupportsVision = model.SupportsVision || entry.SupportsVision
        };
    }

    public static Dictionary<string, OpenRouterBenchmarkEntry> ParseOpenRouterCatalog(string json)
    {
        var map = BuildBuiltInSeed();
        if (string.IsNullOrWhiteSpace(json))
        {
            return map;
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return map;
        }

        foreach (var item in data.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                ? idEl.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            var slug = NormalizeSlug(id);
            if (string.IsNullOrEmpty(slug))
            {
                continue;
            }

            var intelligence = ExtractIntelligenceScore(item);
            var supportsTools = HasStringInArray(item, "supported_parameters", "tools");
            var supportsVision = false;
            if (item.TryGetProperty("architecture", out var arch) && arch.ValueKind == JsonValueKind.Object)
            {
                supportsVision = HasStringInArray(arch, "input_modalities", "image");
            }

            if (intelligence <= 0 && !supportsTools && !supportsVision)
            {
                continue;
            }

            var entry = new OpenRouterBenchmarkEntry(
                intelligence,
                supportsTools,
                supportsVision,
                "openrouter-live");

            // Prefer entries that actually have an IntelligenceScore over ones without
            if (!map.TryGetValue(slug, out var existing) ||
                entry.IntelligenceScore > 0 ||
                existing.IntelligenceScore <= 0)
            {
                map[slug] = entry;
            }
        }

        return map;
    }

    public static bool TryMatch(
        string modelId,
        IReadOnlyDictionary<string, OpenRouterBenchmarkEntry> map,
        out OpenRouterBenchmarkEntry entry)
    {
        ArgumentNullException.ThrowIfNull(map);
        var slug = NormalizeSlug(modelId);
        if (string.IsNullOrEmpty(slug))
        {
            entry = default!;
            return false;
        }

        if (map.TryGetValue(slug, out entry!))
        {
            return true;
        }

        // Fuzzy strip common hosting/snapshot suffixes (-versatile, -instruct, -preview, -latest, -it)
        var stripped = StripSuffixes(slug);
        if (map.TryGetValue(stripped, out entry!))
        {
            return true;
        }

        // Prefix/contains match for versioned snapshots (e.g. llama-3.3-70b-versatile -> llama-3.3-70b-instruct)
        foreach (var kv in map)
        {
            if (kv.Key.StartsWith(stripped, StringComparison.OrdinalIgnoreCase) ||
                stripped.StartsWith(kv.Key, StringComparison.OrdinalIgnoreCase))
            {
                entry = kv.Value;
                return true;
            }
        }

        entry = default!;
        return false;
    }

    public static string NormalizeSlug(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return string.Empty;
        }

        var s = modelId.Trim().TrimStart('~');
        if (s.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
        {
            s = s["models/".Length..];
        }

        var slashIdx = s.LastIndexOf('/');
        if (slashIdx >= 0 && slashIdx + 1 < s.Length)
        {
            s = s[(slashIdx + 1)..];
        }

        var colonIdx = s.IndexOf(':', StringComparison.Ordinal);
        if (colonIdx >= 0)
        {
            s = s[..colonIdx];
        }

        return s;
    }

    private static string StripSuffixes(string slug)
    {
        var suffixes = new[]
        {
            "-customtools", "-versatile", "-instruct", "-preview", "-latest", "-it"
        };
        var current = slug;
        bool changed;
        do
        {
            changed = false;
            foreach (var suffix in suffixes)
            {
                if (current.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && current.Length > suffix.Length + 2)
                {
                    current = current[..^suffix.Length];
                    changed = true;
                }
            }
        } while (changed);
        return current;
    }

    private static int ExtractIntelligenceScore(JsonElement item)
    {
        if (!item.TryGetProperty("benchmarks", out var benchmarks) || benchmarks.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        if (benchmarks.TryGetProperty("artificial_analysis", out var aa) &&
            aa.ValueKind == JsonValueKind.Object &&
            aa.TryGetProperty("intelligence_index", out var aaIdx) &&
            aaIdx.ValueKind == JsonValueKind.Number &&
            aaIdx.TryGetDouble(out var aaVal) &&
            aaVal > 0)
        {
            // Artificial Analysis Intelligence Index spans ~10..70 for current frontier models;
            // map cleanly onto ModelHub's 1..99 scale.
            return Math.Clamp((int)Math.Round(30.0 + aaVal * 1.05), 1, 99);
        }

        if (benchmarks.TryGetProperty("design_arena", out var arena) && arena.ValueKind == JsonValueKind.Array)
        {
            double bestElo = 0;
            foreach (var entry in arena.EnumerateArray())
            {
                if (entry.TryGetProperty("elo", out var eloEl) &&
                    eloEl.ValueKind == JsonValueKind.Number &&
                    eloEl.TryGetDouble(out var elo) &&
                    elo > bestElo)
                {
                    bestElo = elo;
                }
            }
            if (bestElo > 0)
            {
                return Math.Clamp((int)Math.Round(40.0 + (bestElo - 1000.0) * 0.12), 1, 99);
            }
        }

        return 0;
    }

    private static bool HasStringInArray(JsonElement obj, string propName, string target)
    {
        if (!obj.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return false;
        }
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.String &&
                string.Equals(el.GetString(), target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static Dictionary<string, OpenRouterBenchmarkEntry> BuildBuiltInSeed()
    {
        // Offline seed from OpenRouter / Artificial Analysis & Design Arena rankings
        return new Dictionary<string, OpenRouterBenchmarkEntry>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-fable-5.2"] = new(98, true, true, "seed"),
            ["gpt-6.3-astra"] = new(97, true, true, "seed"),
            ["gpt-6.2-astra"] = new(95, true, true, "seed"),
            ["gemini-4-neon"] = new(95, true, true, "seed"),
            ["gemini-4-carbon"] = new(93, true, true, "seed"),
            ["claude-opus-5.5"] = new(92, true, true, "seed"),
            ["gpt-6-astra"] = new(90, true, true, "seed"),
            ["gpt-6.2-sol"] = new(90, true, true, "seed"),
            ["claude-sonnet-5.5"] = new(88, true, true, "seed"),
            ["gpt-6.1-sol"] = new(88, true, true, "seed"),
            ["gemini-4-hydrogen"] = new(87, true, true, "seed"),
            ["gemini-4-argon"] = new(84, true, true, "seed"),
            ["gpt-6.1-terra"] = new(84, true, true, "seed"),
            ["claude-fable-5.1"] = new(83, true, true, "seed"),
            ["kimi-k3.1-pro"] = new(79, true, true, "seed"),
            ["gemini-3.1-pro"] = new(86, true, true, "seed"),
            ["gemini-2.5-pro"] = new(82, true, true, "seed"),
            ["gemini-3.8-flash"] = new(76, true, true, "seed"),
            ["gemini-3.7-flash"] = new(74, true, true, "seed"),
            ["gemini-3.6-flash"] = new(72, true, true, "seed"),
            ["gemini-3.5-flash"] = new(71, true, true, "seed"),
            ["gemini-2.5-flash"] = new(69, true, true, "seed"),
            ["gemini-3.1-flash-lite"] = new(63, true, true, "seed"),
            ["gemini-2.5-flash-lite"] = new(61, true, true, "seed"),
            ["qwen3.8-max-0902"] = new(66, true, false, "seed"),
            ["qwen3.8-flash"] = new(59, true, true, "seed"),
            ["qwen3.8-27b"] = new(51, true, true, "seed"),
            ["deepseek-v4.1-flash-1214"] = new(78, true, true, "seed"),
            ["deepseek-r1"] = new(76, true, false, "seed"),
            ["deepseek-v3"] = new(75, true, false, "seed"),
            ["llama-3.3-70b"] = new(72, true, false, "seed"),
            ["gpt-oss-120b"] = new(74, true, false, "seed"),
            ["gpt-oss-20b"] = new(58, true, false, "seed"),
            ["gemma-4-31b"] = new(65, true, true, "seed"),
            ["gemma-4-26b-a4b"] = new(62, true, true, "seed")
        };
    }

    public void Dispose()
    {
        _fetchLock.Dispose();
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }
}
