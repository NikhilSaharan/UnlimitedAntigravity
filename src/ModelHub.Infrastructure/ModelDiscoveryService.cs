using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelHub.Core;
using Serilog;

namespace ModelHub.Infrastructure;

/// <summary>
/// Manages provider credential verification and dynamic model catalog discovery.
/// Populates models immediately on key add, supports manual refresh, and tracks 24h freshness.
/// </summary>
public sealed class ModelDiscoveryService : IModelDiscoveryService
{
    public const string LastCatalogRefreshSettingKey = "last_catalog_refresh_utc";

    private readonly ModelHubDbContext _db;
    private readonly Dictionary<string, ILlmProvider> _providers;
    private readonly OpenRouterBenchmarkService? _benchmarks;
    private readonly bool _probeModelsOnRefresh;

    public ModelDiscoveryService(
        ModelHubDbContext db,
        IEnumerable<ILlmProvider> providers,
        OpenRouterBenchmarkService? benchmarks = null,
        bool probeModelsOnRefresh = false)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(providers);
        _benchmarks = benchmarks;
        _probeModelsOnRefresh = probeModelsOnRefresh;

        _db = db;
        _providers = new Dictionary<string, ILlmProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            _providers[provider.Descriptor.Id] = provider;
        }
    }

    /// <summary>
    /// Adds an API key (encrypted via DPAPI), validates it against the provider endpoint,
    /// and if valid immediately refreshes that provider's model catalog.
    /// </summary>
    public async Task<CredentialAddResult> AddAndVerifyCredentialAsync(
        string providerId,
        string label,
        string plaintextApiKey,
        string? accountId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(plaintextApiKey);

        if (!_providers.TryGetValue(providerId, out var provider))
        {
            throw new ArgumentException($"Unknown provider '{providerId}'.", nameof(providerId));
        }

        var canonicalProviderId = provider.Descriptor.Id;
        var credentialId = Guid.NewGuid().ToString();
        var secretBytes = Encoding.UTF8.GetBytes(plaintextApiKey);

        _db.UpsertCredential(credentialId, canonicalProviderId, label.Trim(), secretBytes, accountId?.Trim());

        var transientCred = new Credential
        {
            Provider = canonicalProviderId,
            Label = label.Trim(),
            PlaintextApiKey = plaintextApiKey,
            AccountId = accountId?.Trim()
        };

        var check = await provider.ValidateKeyAsync(transientCred, ct).ConfigureAwait(false);
        _db.UpdateCredentialStatus(credentialId, check.Status.ToString());

        var discoveredCount = 0;
        var refreshed = false;
        var errorMessage = check.ErrorMessage;

        var finalStatus = check.Status;
        if (check.Status != KeyStatus.Invalid)
        {
            var refresh = await RefreshProviderAsync(canonicalProviderId, ct).ConfigureAwait(false);
            refreshed = refresh.Success;
            discoveredCount = refresh.StoredCount;
            if (refresh.Success && refresh.StoredCount > 0 && finalStatus == KeyStatus.Unknown)
            {
                finalStatus = KeyStatus.Valid;
                _db.UpdateCredentialStatus(credentialId, finalStatus.ToString());
            }
            if (!refresh.Success && string.IsNullOrWhiteSpace(errorMessage))
            {
                errorMessage = refresh.ErrorMessage;
            }
        }

        return new CredentialAddResult
        {
            CredentialId = credentialId,
            ProviderId = canonicalProviderId,
            KeyStatus = finalStatus,
            StatusCode = check.StatusCode,
            ErrorMessage = errorMessage,
            DiscoveredModelsCount = discoveredCount,
            CatalogRefreshed = refreshed
        };
    }

    /// <summary>
    /// Removes a credential and clears provider models if no credentials remain for that provider.
    /// </summary>
    public void RemoveCredential(string credentialId, string providerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialId);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);

        _db.DeleteCredential(credentialId);
        var remaining = _db.GetCredentials(providerId);
        if (remaining.Count == 0)
        {
            _db.DeleteModelsForProvider(providerId);
        }
    }

    /// <summary>
    /// Fetches, filters, normalizes, and persists the model catalog for a single provider.
    /// </summary>
    public async Task<ModelRefreshResult> RefreshProviderAsync(string providerId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);

        if (!_providers.TryGetValue(providerId, out var provider))
        {
            return new ModelRefreshResult
            {
                ProviderId = providerId,
                Success = false,
                ErrorMessage = $"Unknown provider '{providerId}'."
            };
        }

        var canonicalId = provider.Descriptor.Id;
        var candidates = _db.GetCredentials(canonicalId)
            .Where(c => c.Enabled && !string.Equals(c.Status, KeyStatus.Invalid.ToString(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => string.Equals(c.Status, KeyStatus.Valid.ToString(), StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (candidates.Count == 0)
        {
            return new ModelRefreshResult
            {
                ProviderId = canonicalId,
                Success = false,
                ErrorMessage = $"No active credentials configured for provider '{canonicalId}'."
            };
        }

        string? lastError = null;
        foreach (var credRecord in candidates)
        {
            var decrypted = _db.TryGetDecryptedSecret(credRecord.Id);
            if (decrypted is null || decrypted.Length == 0)
            {
                lastError = "Unable to decrypt stored credential.";
                continue;
            }

            var transientCred = new Credential
            {
                Provider = canonicalId,
                Label = credRecord.Label,
                PlaintextApiKey = Encoding.UTF8.GetString(decrypted),
                AccountId = credRecord.AccountId
            };

            try
            {
                var rawModels = await provider.ListModelsAsync(transientCred, ct).ConfigureAwait(false);
                if (_benchmarks is not null)
                {
                    rawModels = await _benchmarks.EnrichBatchAsync(rawModels, ct).ConfigureAwait(false);
                }
                var filtered = new List<ModelRecord>();
                var excludedCount = 0;

                foreach (var raw in rawModels)
                {
                    if (!ModelCatalogFilter.IsSupportedChatModel(raw))
                    {
                        excludedCount++;
                        continue;
                    }

                    var normalized = ModelCatalogFilter.NormalizeDefaults(raw);
                    filtered.Add(new ModelRecord
                    {
                        Provider = canonicalId,
                        ModelId = normalized.ModelId,
                        DisplayName = normalized.DisplayName,
                        ContextLength = normalized.ContextLength,
                        MaxOutput = normalized.MaxOutputTokens,
                        SupportsTools = normalized.SupportsTools,
                        SupportsVision = normalized.SupportsVision,
                        IsFree = normalized.IsFree,
                        Enabled = true,
                        Rank = normalized.Rank,
                        LastSeen = DateTime.UtcNow
                    });
                }

                if (_probeModelsOnRefresh && filtered.Count > 0)
                {
                    var (verified, prunedCount) = await FilterAvailableChatModelsAsync(
                        provider,
                        transientCred,
                        filtered,
                        ct).ConfigureAwait(false);
                    filtered = verified;
                    excludedCount += prunedCount;
                }

                _db.UpsertDiscoveredModels(canonicalId, filtered);
                _db.SetSetting($"last_refresh:{canonicalId}", DateTime.UtcNow.ToString("o"));

                Log.Information(
                    "Refreshed {Provider} catalog: {Stored} models stored, {Excluded} non-chat excluded",
                    canonicalId,
                    filtered.Count,
                    excludedCount);

                return new ModelRefreshResult
                {
                    ProviderId = canonicalId,
                    Success = true,
                    TotalFetched = rawModels.Count,
                    StoredCount = filtered.Count,
                    ExcludedCount = excludedCount
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                lastError = ex.Message;
            }
            catch (TaskCanceledException ex)
            {
                lastError = ex.Message;
            }
            catch (InvalidOperationException ex)
            {
                lastError = ex.Message;
            }
            catch (ArgumentException ex)
            {
                lastError = ex.Message;
            }
            catch (ProviderException ex)
            {
                lastError = ex.Message;
                if (ex.StatusCode is 401 or 403)
                {
                    _db.UpdateCredentialStatus(credRecord.Id, KeyStatus.Invalid.ToString());
                }
            }
            catch (JsonException ex)
            {
                lastError = ex.Message;
            }
        }

        Log.Warning(
            "Failed to refresh {Provider} catalog: {Error}",
            canonicalId,
            lastError ?? "unknown error");

        return new ModelRefreshResult
        {
            ProviderId = canonicalId,
            Success = false,
            ErrorMessage = lastError ?? $"Failed to refresh catalog for '{canonicalId}'."
        };
    }

    /// <summary>
    /// Refreshes catalogs for all providers with active credentials.
    /// When <paramref name="onlyIfStale"/> is true, skips if refreshed within the last 24 hours.
    /// </summary>
    public async Task<IReadOnlyList<ModelRefreshResult>> RefreshAllAsync(bool onlyIfStale = false, CancellationToken ct = default)
    {
        if (onlyIfStale && !IsCatalogStale(TimeSpan.FromHours(24)))
        {
            return Array.Empty<ModelRefreshResult>();
        }

        var activeProviders = _db.GetCredentials()
            .Where(c => c.Enabled && !string.Equals(c.Status, KeyStatus.Invalid.ToString(), StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Provider)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var results = new List<ModelRefreshResult>(activeProviders.Count);
        foreach (var providerId in activeProviders)
        {
            ct.ThrowIfCancellationRequested();
            var res = await RefreshProviderAsync(providerId, ct).ConfigureAwait(false);
            results.Add(res);
        }

        if (results.Any(r => r.Success))
        {
            _db.SetSetting(LastCatalogRefreshSettingKey, DateTime.UtcNow.ToString("o"));
        }

        if (_benchmarks is not null && !onlyIfStale)
        {
            await _benchmarks.SyncDatabaseRanksAsync(_db, forceRefresh: true, ct).ConfigureAwait(false);
        }

        return results;
    }

    public Task<(int UpdatedCount, int CatalogSize)> SyncBenchmarksAsync(CancellationToken ct = default)
    {
        if (_benchmarks is null)
        {
            return Task.FromResult((0, 0));
        }

        return _benchmarks.SyncDatabaseRanksAsync(_db, forceRefresh: true, ct);
    }

    /// <summary>
    /// Probes enabled chat models across all active providers with a 1-token check
    /// and disables models with 0/0 quota, 402/403 entitlement errors, or 404/410 unavailability.
    /// </summary>
    public async Task<(int CheckedCount, int WorkingCount, int DisabledCount)> VerifyWorkingModelsAsync(
        CancellationToken ct = default)
    {
        var enabledModels = _db.GetModels()
            .Where(m => m.Enabled &&
                        string.Equals(ModelCatalogFilter.ClassifyCategory(m.ModelId), "chat", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var credsByProvider = _db.GetCredentials()
            .Where(c => c.Enabled && !string.Equals(c.Status, KeyStatus.Invalid.ToString(), StringComparison.OrdinalIgnoreCase))
            .GroupBy(c => c.Provider, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(c => string.Equals(c.Status, KeyStatus.Valid.ToString(), StringComparison.OrdinalIgnoreCase)).First(),
                StringComparer.OrdinalIgnoreCase);

        var checkedCount = 0;
        var workingCount = 0;
        var disabledCount = 0;

        using var gate = new SemaphoreSlim(6);
        var tasks = enabledModels.Select(async model =>
        {
            if (!_providers.TryGetValue(model.Provider, out var provider) ||
                !credsByProvider.TryGetValue(model.Provider, out var credRecord))
            {
                return;
            }

            var secret = _db.TryGetDecryptedSecret(credRecord.Id);
            if (secret is null || secret.Length == 0)
            {
                return;
            }

            var transientCred = new Credential
            {
                Provider = model.Provider,
                Label = credRecord.Label,
                PlaintextApiKey = Encoding.UTF8.GetString(secret),
                AccountId = credRecord.AccountId
            };

            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Interlocked.Increment(ref checkedCount);
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromSeconds(10));

                var req = new ChatRequest
                {
                    Model = model.ModelId,
                    Message = "hi",
                    MaxTokens = 1,
                    Stream = false
                };

                var resp = await provider.SendChatAsync(transientCred, req, probeCts.Token).ConfigureAwait(false);
                if (!resp.IsError)
                {
                    Interlocked.Increment(ref workingCount);
                    return;
                }

                var isZeroQuota =
                    resp.StatusCode == 429 &&
                    !string.IsNullOrWhiteSpace(resp.ErrorMessage) &&
                    (resp.ErrorMessage.Contains("limit: 0", StringComparison.OrdinalIgnoreCase) ||
                     resp.ErrorMessage.Contains("limit:0", StringComparison.OrdinalIgnoreCase) ||
                     resp.ErrorMessage.Contains("quotaValue\": \"0\"", StringComparison.OrdinalIgnoreCase));

                var isPermanentlyUnusable =
                    isZeroQuota ||
                    resp.UpstreamError is UpstreamErrorType.ModelUnavailable
                        or UpstreamErrorType.ModelNotAllowed
                        or UpstreamErrorType.PaymentRequired ||
                    resp.StatusCode is 400 or 402 or 403 or 404 or 410;

                if (isPermanentlyUnusable)
                {
                    _db.SetModelEnabled(model.Provider, model.ModelId, false);
                    Interlocked.Increment(ref disabledCount);
                    Log.Information(
                        "Disabled unusable model {Provider}/{Model} during verification ({Status}: {Error})",
                        model.Provider,
                        model.ModelId,
                        resp.StatusCode,
                        resp.ErrorMessage);
                }
                else
                {
                    // Transient 429 (with non-zero quota) or 5xx/timeout: keep enabled
                    Interlocked.Increment(ref workingCount);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or InvalidOperationException)
            {
                // Timeout/transient error -> keep enabled
                Interlocked.Increment(ref workingCount);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return (checkedCount, workingCount, disabledCount);
    }

    private static async Task<(List<ModelRecord> Available, int PrunedCount)> FilterAvailableChatModelsAsync(
        ILlmProvider provider,
        Credential transientCred,
        List<ModelRecord> candidates,
        CancellationToken ct)
    {
        var keepFlags = new bool[candidates.Count];
        using var gate = new SemaphoreSlim(8);

        var probeTasks = candidates.Select(async (model, idx) =>
        {
            if (!string.Equals(ModelCatalogFilter.ClassifyCategory(model.ModelId), "chat", StringComparison.OrdinalIgnoreCase))
            {
                keepFlags[idx] = true;
                return;
            }

            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromSeconds(8));

                var req = new ChatRequest
                {
                    Model = model.ModelId,
                    Message = "hi",
                    MaxTokens = 1,
                    Stream = false
                };

                var resp = await provider.SendChatAsync(transientCred, req, probeCts.Token).ConfigureAwait(false);
                if (!resp.IsError)
                {
                    keepFlags[idx] = true;
                    return;
                }

                var isZeroQuota =
                    resp.StatusCode == 429 &&
                    !string.IsNullOrWhiteSpace(resp.ErrorMessage) &&
                    (resp.ErrorMessage.Contains("limit: 0", StringComparison.OrdinalIgnoreCase) ||
                     resp.ErrorMessage.Contains("limit:0", StringComparison.OrdinalIgnoreCase) ||
                     resp.ErrorMessage.Contains("quotaValue\": \"0\"", StringComparison.OrdinalIgnoreCase));

                var isPermanentlyUnusable =
                    isZeroQuota ||
                    resp.UpstreamError is UpstreamErrorType.ModelUnavailable
                        or UpstreamErrorType.ModelNotAllowed
                        or UpstreamErrorType.PaymentRequired ||
                    resp.StatusCode is 400 or 402 or 403 or 404 or 410;

                keepFlags[idx] = !isPermanentlyUnusable;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or InvalidOperationException)
            {
                keepFlags[idx] = true;
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(probeTasks).ConfigureAwait(false);

        var available = new List<ModelRecord>(candidates.Count);
        var pruned = 0;
        for (var i = 0; i < candidates.Count; i++)
        {
            if (keepFlags[i])
            {
                available.Add(candidates[i]);
            }
            else
            {
                pruned++;
            }
        }

        return (available, pruned);
    }

    /// <summary>
    /// Returns true if the global catalog has never been refreshed or is older than <paramref name="maxAge"/>.
    /// </summary>
    public bool IsCatalogStale(TimeSpan maxAge)
    {
        var raw = _db.GetSetting(LastCatalogRefreshSettingKey);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (!DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var lastUtc))
        {
            return true;
        }

        return DateTime.UtcNow - lastUtc >= maxAge;
    }
}
