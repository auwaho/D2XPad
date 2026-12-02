using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace D2XPad.Live;

internal sealed class HidHideRecoveryException(string message, Exception? innerException = null) : IOException(message, innerException) { }

internal sealed record HidHideOwnership(string? AddedDevice, string[] AddedApplications, string? TemporaryActivationDevice = null)
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    internal static HidHideOwnership Plan(string deviceInstanceId, string[] executableImages,
        string[] hiddenDevices, string[] allowedApplications, bool filterActive)
    {
        if (!filterActive && HasOtherDevices(hiddenDevices, deviceInstanceId))
            throw new InvalidOperationException("HidHide has rules for other devices. Enable device hiding in HidHide to hide this controller.");

        return new(hiddenDevices.Contains(deviceInstanceId, Paths) ? null : deviceInstanceId,
            executableImages.Distinct(Paths).Where(path => !allowedApplications.Contains(path, Paths)).ToArray(),
            filterActive ? null : deviceInstanceId);
    }

    internal bool CanRestoreInactive(string[] currentHiddenDevices) =>
        TemporaryActivationDevice is { } device && !HasOtherDevices(currentHiddenDevices, device);

    internal string[] RestoreHiddenDevices(string[] current) => AddedDevice == null ? current
        : current.Where(path => !Paths.Equals(path, AddedDevice)).ToArray();

    internal string[] RestoreAllowedApplications(string[] current) => AddedApplications.Length == 0 ? current
        : current.Where(path => !AddedApplications.Contains(path, Paths)).ToArray();

    private static bool HasOtherDevices(string[] hiddenDevices, string selected) =>
        hiddenDevices.Any(device => !Paths.Equals(device, selected));
}

internal sealed class HidHideLease : IPhysicalHidingLease
{
    private const string RecoverMessage = "Couldn't restore the controller. Check HidHide and reopen D2XPad to retry.";
    private const string ReservationName = @"Global\D2XPad.HidHide.Lease";
    private const int JournalSizeLimit = 262_144;
    private const uint MoveWriteThrough = 0x8;
    private static readonly TimeSpan GuardTimeout = TimeSpan.FromSeconds(5);
    private sealed record Owner(int ProcessId, long StartTimeUtcTicks);
    private sealed record Journal(Owner Owner, HidHideOwnership Ownership);

    private readonly Process guard;
    private readonly EventWaitHandle reservation;
    private readonly Owner owner;
    private readonly string journalPath;
    private int disposed;

    private HidHideLease(Process guard, Owner owner, string journalPath, EventWaitHandle reservation)
    {
        this.guard = guard;
        this.reservation = reservation;
        this.owner = owner;
        this.journalPath = journalPath;
        GuardExit = guard.WaitForExitAsync();
    }

    public Task GuardExit { get; }

    public static async Task<IPhysicalHidingLease> StartAsync(string deviceInterfacePath, CancellationToken token)
    {
        var reservation = await ReserveAsync(token).ConfigureAwait(false);
        try { return await StartReservedAsync(deviceInterfacePath, token, reservation).ConfigureAwait(false); }
        catch { reservation.Dispose(); throw; }
    }

    // HidHide configuration is machine-wide. Keep the reservation alive in both the
    // owner and its guard until restoration, even if either process exits unexpectedly.
    private static async Task<EventWaitHandle> ReserveAsync(CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var reservation = new EventWaitHandle(false, EventResetMode.ManualReset, ReservationName, out bool created);
                if (created) return reservation;
                reservation.Dispose();
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new InvalidOperationException("Controller hiding is reserved by another Windows session.", ex);
            }
            if (timer.Elapsed >= GuardTimeout)
                throw new InvalidOperationException("Another D2XPad session is using or restoring controller hiding.");
            await Task.Delay(100, token).ConfigureAwait(false);
        }
    }

    private static async Task<IPhysicalHidingLease> StartReservedAsync(string deviceInterfacePath, CancellationToken token,
        EventWaitHandle reservation)
    {
        if (await RecoverStaleAsync().ConfigureAwait(false) is { } recoveryProblem)
            throw new InvalidOperationException(recoveryProblem);

        string instanceId = HidHideDriver.ResolveDeviceInstanceId(deviceInterfacePath);
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Couldn't find the converter executable.");
        if (!Path.GetFileName(executable).Equals("D2XPad.Live.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Use D2XPad.Live.exe to hide the physical controller.");
        string desktop = Path.Combine(AppContext.BaseDirectory, "D2XPad.exe");
        string liveImage = HidHideDriver.ResolveApplicationImagePath(executable);
        string[] applications = File.Exists(desktop) ? [liveImage, HidHideDriver.ResolveApplicationImagePath(desktop)] : [liveImage];
        if (!IsHidInstance(instanceId) || applications.Any(path => !IsD2XPadImage(path)))
            throw new IOException("Couldn't identify the selected controller and D2XPad executables for HidHide.");

        using var current = Process.GetCurrentProcess();
        var owner = new Owner(current.Id, current.StartTime.ToUniversalTime().Ticks);
        var id = Guid.NewGuid();
        string journalPath = JournalPath(id);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("--hidhide-guard");
        start.ArgumentList.Add(owner.ProcessId.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(id.ToString("N"));
        var lease = new HidHideLease(Process.Start(start) ?? throw new IOException("Couldn't start the HidHide recovery process."),
            owner, journalPath, reservation);

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(GuardTimeout);
            string? reply;
            try { reply = await lease.guard.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new IOException("The HidHide recovery process did not become ready.");
            }
            if (reply != Ready(owner) || lease.GuardExit.IsCompleted)
                throw new IOException("Couldn't confirm the HidHide recovery process.");

            using var driver = HidHideDriver.Open();
            if (driver.IsInverse) throw new InvalidOperationException("Turn off inverse application cloak in HidHide to hide this controller.");
            bool filterActive = driver.IsActive;
            var hidden = driver.HiddenDevices;
            var allowed = driver.AllowedApplications;
            var ownership = HidHideOwnership.Plan(instanceId, applications, hidden, allowed, filterActive);
            token.ThrowIfCancellationRequested();
            if (ownership.AddedDevice != null || ownership.AddedApplications.Length > 0 || ownership.TemporaryActivationDevice != null)
            {
                WriteJournal(lease.journalPath, new Journal(owner, ownership));
                if (lease.GuardExit.IsCompleted) throw new IOException("The HidHide recovery process ended before hiding the controller.");
                if (ownership.AddedApplications.Length > 0) driver.AllowedApplications = [.. allowed, .. ownership.AddedApplications];
                var savedApplications = driver.AllowedApplications;
                if (applications.Any(image => !savedApplications.Contains(image, StringComparer.OrdinalIgnoreCase)))
                    throw new IOException("HidHide did not grant D2XPad access to the selected controller.");
                token.ThrowIfCancellationRequested();
                if (ownership.AddedDevice is { } device) driver.HiddenDevices = [.. hidden, device];
                if (!driver.HiddenDevices.Contains(instanceId, StringComparer.OrdinalIgnoreCase))
                    throw new IOException("HidHide did not save the rule for the selected controller.");
                if (ownership.TemporaryActivationDevice != null) driver.IsActive = true;
            }
            if (lease.GuardExit.IsCompleted) throw new IOException("The HidHide recovery process ended while hiding the controller.");
            return lease;
        }
        catch (Exception startError)
        {
            try { await lease.DisposeAsync().ConfigureAwait(false); }
            catch (Exception restoreError) when (IsRecoverable(restoreError))
            {
                throw new HidHideRecoveryException(RecoverMessage, new AggregateException(startError, restoreError));
            }
            throw;
        }
    }

    public static async Task<int> RunGuardAsync(string ownerPid, string leaseId)
    {
        if (!int.TryParse(ownerPid, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0 ||
            !Guid.TryParseExact(leaseId, "N", out var id)) return 2;

        try
        {
            using var process = Process.GetProcessById(pid);
            using var reservation = EventWaitHandle.OpenExisting(ReservationName);
            // Open the handle before acknowledging readiness, so a later use of the PID cannot change the owner.
            _ = process.SafeHandle;
            var owner = new Owner(pid, process.StartTime.ToUniversalTime().Ticks);
            var ownerExit = process.WaitForExitAsync();
            Console.WriteLine(Ready(owner));
            if (await Task.WhenAny(ownerExit, Task.Run(() => Console.In.ReadLine())).ConfigureAwait(false) == ownerExit)
                await ownerExit.ConfigureAwait(false);
            await RestoreAsync(JournalPath(id), owner, waitForDriver: true).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (IsRecoverable(ex)) { return 1; }
    }

    public static async Task<string?> RecoverStaleAsync()
    {
        try
        {
            string directory = JournalDirectory();
            if (!Directory.Exists(directory)) return null;
            bool failed = false;
            foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)) continue;
                try
                {
                    var journal = ReadJournal(path);
                    if (journal != null && !OwnerIsAlive(journal.Owner))
                        await RestoreAsync(path, journal.Owner).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsRecoverable(ex)) { failed = true; }
            }
            return failed ? RecoverMessage : null;
        }
        catch (Exception ex) when (IsRecoverable(ex)) { return RecoverMessage; }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try
        {
            try { guard.StandardInput.Close(); }
            catch (IOException) { } // The guard already closed the pipe.
            try { await GuardExit.WaitAsync(GuardTimeout).ConfigureAwait(false); }
            catch (TimeoutException) { } // Recover directly if the guard cannot finish in time.
            await RestoreAsync(journalPath, owner).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsRecoverable(ex)) { throw new HidHideRecoveryException(RecoverMessage, ex); }
        finally { guard.Dispose(); reservation.Dispose(); }
    }

    private static string Ready(Owner owner) => $"READY {owner.StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture)}";

    private static string JournalDirectory() => Path.GetFullPath(Environment.GetEnvironmentVariable("D2XPAD_HIDHIDE_STATE_DIR") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "D2XPad", "hidhide"));

    private static string JournalPath(Guid id) => Path.Combine(JournalDirectory(), id.ToString("N") + ".json");

    private static void WriteJournal(string path, Journal journal)
    {
        byte[] contents = JsonSerializer.SerializeToUtf8Bytes(journal);
        if (contents.Length > JournalSizeLimit) throw new InvalidDataException("The HidHide recovery record is too large.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(contents);
                stream.Flush(flushToDisk: true);
            }
            if (!MoveFileExW(temporary, path, MoveWriteThrough))
                throw new IOException("Couldn't save the HidHide recovery record.", new Win32Exception(Marshal.GetLastWin32Error()));
        }
        finally { File.Delete(temporary); }
    }

    private static Journal? ReadJournal(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > JournalSizeLimit) throw new InvalidDataException("The HidHide recovery record is too large.");
            var journal = JsonSerializer.Deserialize<Journal>(stream);
            if (journal?.Owner is not { ProcessId: > 0, StartTimeUtcTicks: > 0 } ||
                journal.Ownership?.AddedApplications is not { Length: <= 2 } applications || applications.Any(path => !IsD2XPadImage(path)) ||
                (journal.Ownership.AddedDevice is { } id && !IsHidInstance(id)) ||
                (journal.Ownership.TemporaryActivationDevice is { } device &&
                    (!IsHidInstance(device) || (journal.Ownership.AddedDevice is { } added &&
                        !device.Equals(added, StringComparison.OrdinalIgnoreCase)))))
                throw new InvalidDataException("The HidHide recovery record is invalid.");
            return journal;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static bool IsHidInstance(string path) => path.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase) && !path.Contains('\0');

    private static bool IsD2XPadImage(string? path) => path != null && path.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) &&
        !path.Contains('\0') && (path.EndsWith(@"\D2XPad.Live.exe", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(@"\D2XPad.exe", StringComparison.OrdinalIgnoreCase));

    private static bool OwnerIsAlive(Owner owner)
    {
        try
        {
            using var process = Process.GetProcessById(owner.ProcessId);
            return process.StartTime.ToUniversalTime().Ticks == owner.StartTimeUtcTicks && !process.HasExited;
        }
        catch (ArgumentException) { return false; } // PID is absent.
        catch (InvalidOperationException) { return false; } // The identified process exited before the check.
        catch (Win32Exception) { return true; } // An inaccessible process is not evidence that the owner ended.
    }

    private static async Task RestoreAsync(string path, Owner owner, bool waitForDriver = false)
    {
        var elapsed = Stopwatch.StartNew();
        while (ReadJournal(path) != null)
        {
            try
            {
                using var driver = HidHideDriver.Open();
                var journal = ReadJournal(path);
                if (journal == null) return; // The other recovery process finished under the driver lock.
                if (journal.Owner != owner) throw new InvalidDataException("The HidHide recovery record has a different owner.");

                var hidden = driver.HiddenDevices;
                // Other rules may have been added while conversion was running. Keep the filter active for them.
                if (journal.Ownership.CanRestoreInactive(hidden) && driver.IsActive && !driver.IsInverse)
                    driver.IsActive = false;
                var restoredHidden = journal.Ownership.RestoreHiddenDevices(hidden);
                if (restoredHidden.Length != hidden.Length) driver.HiddenDevices = restoredHidden;

                var allowed = driver.AllowedApplications;
                var restoredAllowed = journal.Ownership.RestoreAllowedApplications(allowed);
                if (restoredAllowed.Length != allowed.Length) driver.AllowedApplications = restoredAllowed;

                File.Delete(path);
                return;
            }
            catch (Exception ex) when (DriverBusy(ex) && (waitForDriver || elapsed.Elapsed < TimeSpan.FromSeconds(3)))
            {
                await Task.Delay(elapsed.Elapsed < GuardTimeout ? 100 : 1000).ConfigureAwait(false);
            }
        }
    }

    private static bool DriverBusy(Exception exception) =>
        exception.GetBaseException() is Win32Exception { NativeErrorCode: 5 or 32 or 33 or 170 };

    private static bool IsRecoverable(Exception exception) => exception is IOException or InvalidDataException or
        UnauthorizedAccessException or Win32Exception or JsonException or InvalidOperationException or ArgumentException or NotSupportedException;

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string source, string destination, uint flags);
}
