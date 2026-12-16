using System;
using System.Security.Principal;
using System.Threading;

namespace ModelHub.Infrastructure;

/// <summary>
/// Enforces a single running instance per Windows user via a named Mutex
/// and signals an already-running instance via an EventWaitHandle.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activateEvent;
    private readonly CancellationTokenSource _cts = new();
    private Thread? _listenerThread;
    private bool _ownsMutex;

    public bool IsPrimaryInstance { get; }

    public SingleInstanceGuard(string? scopeName = null)
    {
        var userSid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        var baseName = string.IsNullOrWhiteSpace(scopeName)
            ? $"Local\\ModelHub.SingleInstance.{userSid}"
            : scopeName;

        _mutex = new Mutex(initiallyOwned: true, name: baseName, out var createdNew);
        _ownsMutex = createdNew;
        IsPrimaryInstance = createdNew;
        _activateEvent = new EventWaitHandle(
            initialState: false,
            mode: EventResetMode.AutoReset,
            name: $"{baseName}.Activate");
    }

    public void SignalPrimaryInstance()
    {
        try
        {
            _activateEvent.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void StartActivationListener(Action onActivate)
    {
        ArgumentNullException.ThrowIfNull(onActivate);
        if (!IsPrimaryInstance || _listenerThread is not null)
        {
            return;
        }

        _listenerThread = new Thread(() =>
        {
            var handles = new WaitHandle[] { _activateEvent, _cts.Token.WaitHandle };
            while (!_cts.IsCancellationRequested)
            {
                var signaled = WaitHandle.WaitAny(handles);
                if (signaled == 0)
                {
                    onActivate();
                }
                else
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "ModelHub.SingleInstanceListener"
        };
        _listenerThread.Start();
    }

    public void Dispose()
    {
        _cts.Cancel();
        if (_ownsMutex)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
            }
            _ownsMutex = false;
        }
        _mutex.Dispose();
        _activateEvent.Dispose();
        _cts.Dispose();
    }
}
