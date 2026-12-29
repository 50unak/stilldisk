using Stilldisk.Cli;
using Stilldisk.Disk;
using Stilldisk.Engine;
using Stilldisk.Scheduler;
using Stilldisk.Vss;

using CancellationTokenSource cts = new();
ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    try
    {
        cts.Cancel();
    }
    catch (ObjectDisposedException)
    {
    }
};

Console.CancelKeyPress += cancelHandler;
try
{
    CliApp app = new(
        Console.Out,
        Console.Error,
        new WindowsDiskDiscovery(),
        new NativeVssProvider(),
        new WindowsPartitionStreamOpener(),
        schedulerService: new TaskSchedulerService(new SchtasksRunner()),
        vssProviderFactory: timeout => new NativeVssProvider(asyncTimeout: timeout));

    return await app.RunAsync(args, cts.Token).ConfigureAwait(false);
}
finally
{
    Console.CancelKeyPress -= cancelHandler;
}
