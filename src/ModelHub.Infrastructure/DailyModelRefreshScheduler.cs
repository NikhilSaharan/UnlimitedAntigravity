using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ModelHub.Core;
using Serilog;

namespace ModelHub.Infrastructure;

/// <summary>
/// Background scheduler that refreshes the model catalog on startup if stale (&gt;24h)
/// and once every 24 hours thereafter.
/// </summary>
public sealed class DailyModelRefreshScheduler : IDisposable
{
    private readonly IModelDiscoveryService _discovery;
    private readonly TimeSpan _interval;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _disposed;

    public DailyModelRefreshScheduler(IModelDiscoveryService discovery, TimeSpan? interval = null)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        _discovery = discovery;
        _interval = interval ?? TimeSpan.FromHours(24);
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_loopTask is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loopTask = Task.Run(() => RunLoopAsync(token), token);
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            await _discovery.RefreshAllAsync(onlyIfStale: true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (HttpRequestException ex)
        {
            Log.Warning(ex, "Initial stale model catalog check failed");
        }
        catch (InvalidOperationException ex)
        {
            Log.Warning(ex, "Initial stale model catalog check failed");
        }

        using var timer = new PeriodicTimer(_interval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                await _discovery.RefreshAllAsync(onlyIfStale: false, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (HttpRequestException ex)
            {
                Log.Warning(ex, "Scheduled daily model catalog refresh failed");
            }
            catch (InvalidOperationException ex)
            {
                Log.Warning(ex, "Scheduled daily model catalog refresh failed");
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_cts is not null)
        {
            _cts.Cancel();
            _cts.Dispose();
            _cts = null;
        }
    }
}
