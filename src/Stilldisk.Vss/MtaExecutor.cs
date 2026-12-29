using System.Collections.Concurrent;

namespace Stilldisk.Vss;

/// <summary>
/// Executes VSS COM calls serially on a dedicated background MTA thread.
/// </summary>
internal sealed class MtaExecutor : IDisposable
{
    private readonly Lock _gate = new();
    private readonly BlockingCollection<Action> _queue = [];
    private readonly Thread _thread;
    private readonly Func<IDisposable?>? _threadScopeFactory;
    private bool _disposed;

    public MtaExecutor(string threadName = "Stilldisk.Vss.MtaWorker", Func<IDisposable?>? threadScopeFactory = null)
    {
        _threadScopeFactory = threadScopeFactory;
        _thread = new Thread(RunLoop)
        {
            IsBackground = true,
            Name = threadName,
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public Task RunAsync(Action action)
    {
        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            try
            {
                action();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    public Task<T> RunAsync<T>(Func<T> func)
    {
        TaskCompletionSource<T> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            try
            {
                tcs.SetResult(func());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    private void Enqueue(Action work)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            _queue.Add(work);
        }
    }

    private void RunLoop()
    {
        using IDisposable? scope = _threadScopeFactory?.Invoke();
        foreach (Action work in _queue.GetConsumingEnumerable())
        {
            work();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _queue.CompleteAdding();
        }

        if (Thread.CurrentThread != _thread && _thread.IsAlive)
        {
            if (_thread.Join(TimeSpan.FromSeconds(5)))
            {
                _queue.Dispose();
            }
        }
    }
}
