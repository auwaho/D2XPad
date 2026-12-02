using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using D2XPad.Capture;
using D2XPad.Live;

internal static class HidHideLifecycleChecks
{
    public static async Task RunAsync()
    {
        await FirstReportAndReconnectAsync();
        await StaleAcquisitionAsync();
        await RecoveryProcessExitAsync();
        Console.WriteLine("Passed HidHide first-report gating, same-path reconnect, sleep, stale acquisition and recovery-process failure.");
    }

    private static async Task FirstReportAndReconnectAsync()
    {
        var acquired = new ConcurrentQueue<FakeLease>();
        var sources = new ConcurrentQueue<string>();
        Task<IPhysicalHidingLease> Acquire(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            sources.Enqueue(path);
            var lease = new FakeLease();
            acquired.Enqueue(lease);
            return Task.FromResult<IPhysicalHidingLease>(lease);
        }

        var hiding = new PhysicalDeviceHiding(true, null, Acquire);
        using var cancel = new CancellationTokenSource();
        Task watch = hiding.WatchAsync(cancel.Token);
        try
        {
            var pad = new HidCollection(1, "same-controller-path", 0x2DC8, 0x2067, 1, 5, "Bluetooth", "selected", 32, [1]);
            var session = new PhysicalSession(pad, PadBindings.PhysicalOnly, _ => { }, () => { }, hiding.SourceChanged);
            byte[] neutral = new byte[32];
            neutral[0] = 1;
            neutral[1] = 15;
            neutral.AsSpan(2, 4).Fill(128);
            var held = (byte[])neutral.Clone();
            held[2] = 0;

            session.Report(pad, [1, 15]);
            session.Report(pad with { Handle = 2 }, neutral);
            Expect(acquired.IsEmpty && !hiding.Status.Active,
                "Malformed packets and stale collection objects cannot activate hiding before a valid report.");
            session.Report(pad, held);
            await UntilAsync(() => acquired.Count == 1 && hiding.Status.Active);
            Expect(session.Connection.WaitingForNeutral,
                "A valid held report must be sufficient for hiding while virtual output still waits for release.");

            session.SetDevice(null);
            await UntilAsync(() => acquired.Single().DisposeCount == 1 && !hiding.Status.Active);
            session.SetDevice(pad);
            Expect(session.Connection.Latest == null && !hiding.Status.Active && acquired.Count == 1,
                "Reconnecting the same interface must wait for a fresh report.");
            session.Report(pad, neutral);
            await UntilAsync(() => acquired.Count == 2 && hiding.Status.Active);
            Expect(sources.All(path => path == pad.Path), "Only the selected physical path can be acquired.");

            session.PowerChanged(true);
            await UntilAsync(() => acquired.Last().DisposeCount == 1 && !hiding.Status.Active);
            session.PowerChanged(false);
            Expect(acquired.Count == 2 && session.Connection.Latest == null,
                "Wake must wait for a new report even when Windows kept the same device handle.");
            session.Report(pad, neutral);
            await UntilAsync(() => acquired.Count == 3 && hiding.Status.Active);
            session.Stop();
            await UntilAsync(() => acquired.Last().DisposeCount == 1 && !hiding.Status.Active);
        }
        finally { await StopAsync(cancel, watch); }
        Expect(acquired.All(lease => lease.DisposeCount == 1), "Every acquired rule must be released exactly once.");
    }

    private static async Task StaleAcquisitionAsync()
    {
        var acquired = new ConcurrentQueue<FakeLease>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<IPhysicalHidingLease> Acquire(string path, CancellationToken token)
        {
            var lease = new FakeLease();
            acquired.Enqueue(lease);
            if (acquired.Count == 1)
            {
                entered.SetResult();
                // Simulate a driver operation that finishes after its attachment has gone away.
                await finishFirst.Task;
            }
            return lease;
        }

        var hiding = new PhysicalDeviceHiding(true, null, Acquire);
        using var cancel = new CancellationTokenSource();
        Task watch = hiding.WatchAsync(cancel.Token);
        try
        {
            hiding.SourceChanged("same-path");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            hiding.SourceChanged(null);
            hiding.SourceChanged("same-path");
            finishFirst.SetResult();
            await UntilAsync(() => acquired.Count == 2 && hiding.Status.Active);
            Expect(acquired.First().DisposeCount == 1 && acquired.Last().DisposeCount == 0,
                "A delayed hide from an old attachment must be rolled back before the identical returning path is hidden again.");
        }
        finally
        {
            finishFirst.TrySetResult();
            await StopAsync(cancel, watch);
        }
        Expect(acquired.All(lease => lease.DisposeCount == 1), "Stop must release the current rule after a stale acquisition.");
    }

    private static async Task RecoveryProcessExitAsync()
    {
        var lease = new FakeLease();
        var hiding = new PhysicalDeviceHiding(true, null,
            (_, _) => Task.FromResult<IPhysicalHidingLease>(lease));
        using var cancel = new CancellationTokenSource();
        Task watch = hiding.WatchAsync(cancel.Token);
        hiding.SourceChanged("selected-path");
        await UntilAsync(() => hiding.Status.Active);
        lease.ExitGuard();
        bool rejected = false;
        try { await watch.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (IOException) { rejected = true; }
        finally { cancel.Cancel(); }
        Expect(rejected && lease.DisposeCount == 1 && !hiding.Status.Active,
            "Losing the recovery process must restore the physical controller and end the conversion watcher.");
    }

    private static async Task StopAsync(CancellationTokenSource cancel, Task watch)
    {
        cancel.Cancel();
        try { await watch.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        var elapsed = Stopwatch.StartNew();
        while (!ready())
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(5))
                throw new TimeoutException("The HidHide lifecycle worker did not reach its expected state.");
            await Task.Delay(1);
        }
    }

    private sealed class FakeLease : IPhysicalHidingLease
    {
        private readonly TaskCompletionSource guard = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int disposed;
        public Task GuardExit => guard.Task;
        public int DisposeCount => Volatile.Read(ref disposed);
        public void ExitGuard() => guard.TrySetResult();
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref disposed);
            guard.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
