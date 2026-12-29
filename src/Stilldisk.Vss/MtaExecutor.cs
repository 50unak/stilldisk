using System.Collections.Concurrent;

namespace Stilldisk.Vss;

/// <summary>
/// Executes VSS COM calls serially on a dedicated background MTA thread.
/// </summary>
internal sealed class MtaExecutor : IDisposable
{
    private readonly Lock _gate = new();
    private readonly BlockingCollection<WorkItem> _queue = [];
    private readonly Thread _thread;
    private readonly Func<IDisposable?>? _threadScopeFactory;
    private Exception? _scopeInitError;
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
        Enqueue(
            () =>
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
            },
            ex => tcs.TrySetException(ex));
        return tcs.Task;
    }

    public Task<T> RunAsync<T>(Func<T> func)
    {
        TaskCompletionSource<T> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(
            () =>
            {
                try
                {
                    tcs.SetResult(func());
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            },
            ex => tcs.TrySetException(ex));
        return tcs.Task;
    }

    private void Enqueue(Action execute, Action<Exception> fail)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_scopeInitError is not null)
            {
                fail(_scopeInitError);
                return;
            }

            _queue.Add(new WorkItem(execute, fail));
        }
    }

    private void RunLoop()
    {
        IDisposable? scope = null;
        try
        {
            scope = _threadScopeFactory?.Invoke();
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _scopeInitError = ex;
            }

            while (_queue.TryTake(out WorkItem item))
            {
                item.Fail(ex);
            }

            return;
        }

        using (scope)
        {
            foreach (WorkItem item in _queue.GetConsumingEnumerable())
            {
                item.Execute();
            }
        }
    }

    internal bool IsWorkerAlive => _thread.IsAlive;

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

    private readonly record struct WorkItem(Action Execute, Action<Exception> Fail);
}
