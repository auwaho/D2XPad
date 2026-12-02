using System.ComponentModel;
using System.Threading.Channels;

namespace D2XPad.Live;

internal sealed record PhysicalHidingStatus(bool Active, string? Problem = null);

internal interface IPhysicalHidingLease : IAsyncDisposable
{
    Task GuardExit { get; }
}

internal sealed class PhysicalDeviceHiding(bool enabled, string? recoveryProblem,
    Func<string, CancellationToken, Task<IPhysicalHidingLease>>? acquire = null)
{
    private sealed record Attachment(string Path)
    {
        public readonly TaskCompletionSource Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Channel<Attachment> attachments = Channel.CreateBounded<Attachment>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true
    });
    private PhysicalHidingStatus status = new(false, recoveryProblem);
    private Attachment? current;

    public bool Enabled => enabled;
    public bool CanApply => enabled && recoveryProblem == null;
    public PhysicalHidingStatus Status => Volatile.Read(ref status);

    // Called under PhysicalSession's lock only on first valid input or a lifecycle transition.
    // The Raw Input thread never waits for the driver or the recovery process.
    public void SourceChanged(string? path)
    {
        if (!CanApply) return;
        var next = path == null ? null : new Attachment(path);
        Interlocked.Exchange(ref current, next)?.Ended.TrySetResult();
        if (next != null) attachments.Writer.TryWrite(next);
    }

    public async Task WatchAsync(CancellationToken token)
    {
        var stopped = Task.Delay(Timeout.Infinite, token);
        await foreach (var attachment in attachments.Reader.ReadAllAsync(token))
        {
            token.ThrowIfCancellationRequested();
            var ended = attachment.Ended.Task;
            if (ended.IsCompleted) continue;

            using var applying = CancellationTokenSource.CreateLinkedTokenSource(token);
            IPhysicalHidingLease lease;
            try
            {
                var acquisition = acquire != null ? acquire(attachment.Path, applying.Token)
                    : HidHideLease.StartAsync(attachment.Path, applying.Token);
                if (await Task.WhenAny(acquisition, ended, stopped) != acquisition)
                    await applying.CancelAsync();
                lease = await acquisition;
            }
            catch (OperationCanceledException) when (ended.IsCompleted && !token.IsCancellationRequested) { continue; }
            catch (Exception ex) when (ex is not HidHideRecoveryException && ex is
                IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException or InvalidDataException or TimeoutException)
            {
                Volatile.Write(ref status, new(false, ex.Message));
                try { await ended.WaitAsync(token); }
                finally { Volatile.Write(ref status, new(false)); }
                continue;
            }

            try
            {
                await using (lease)
                {
                    if (ended.IsCompleted || token.IsCancellationRequested) continue;
                    Volatile.Write(ref status, new(true));
                    if (await Task.WhenAny(lease.GuardExit, ended, stopped) == lease.GuardExit)
                        throw new IOException("The HidHide recovery process stopped. Conversion ended to restore the physical controller.");
                }
            }
            finally { Volatile.Write(ref status, new(false)); }
        }
    }
}
