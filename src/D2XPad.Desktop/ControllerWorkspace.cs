using System.ComponentModel;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using D2XPad.Live;

namespace D2XPad.Desktop;

public partial class MainWindow
{
    private sealed record ControllerRow(ControllerEntry Entry, string Status)
    {
        public string Name => Entry.Layout.DisplayName;
    }

    private IReadOnlyList<ControllerEntry> controllerLibrary = [];
    private ControllerRow[] controllerRows = [];
    private DeviceChoice[] controllerInstances = [];
    private bool updatingControllers, syncingWindowsStartup;
    private HidHideInstallation hidHideInstallation;
    private long nextHidHideCheck;
    private bool hidHideRestartRequired;
    private ControllerEntry? SelectedController => (ControllerList.SelectedItem as ControllerRow)?.Entry;
    private DeviceChoice? SelectedInstance => ControllerInstancePicker.SelectedItem as DeviceChoice;
    private bool LibraryEditable => statusKnown && frame == null && !busy && !exiting && !calibrating;

    private void WorkspaceTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || exiting || !ReferenceEquals(e.Source, WorkspaceTabs)) return;
        if (WorkspaceTabs.SelectedItem == ControllersTab)
        {
            try { RefreshControllerLibrary(); }
            catch (Exception ex) { ShowError("Couldn't load saved controllers.", ex.ToString()); }
            nextDevices = 0;
        }
        Draw();
    }

    private void RefreshControllerLibrary(string? selectedId = null)
    {
        controllerLibrary = LayoutStore.Library();
        UpdateControllerWorkspace(selectedId);
    }

    private void UpdateControllerWorkspace(string? selectedId = null)
    {
        if (WorkspaceTabs.SelectedItem == SettingsTab) UpdateConversionServiceSettings();
        if (WorkspaceTabs.SelectedItem != ControllersTab) return;

        string currentLayout = frame?.LayoutId ?? (DevicePicker.SelectedItem as DeviceChoice)?.LayoutId ?? layout.Id;
        string? target = selectedId ?? SelectedController?.Layout.Id ?? currentLayout;
        var rows = controllerLibrary.Select(entry =>
        {
            string state = entry.IsArchived ? "Archived"
                : frame?.LayoutId == entry.Layout.Id && frame.Connected ? "In use"
                : devices.Any(d => d.LayoutId == entry.Layout.Id) ? "Connected" : "Disconnected";
            return new ControllerRow(entry, $"{entry.Layout.Transport} · {state}");
        }).ToArray();
        updatingControllers = true;
        try
        {
            if (!controllerRows.SequenceEqual(rows))
            {
                controllerRows = rows;
                ControllerList.ItemsSource = rows;
            }
            ControllerList.SelectedItem = controllerRows.FirstOrDefault(row => row.Entry.Layout.Id == target)
                ?? controllerRows.FirstOrDefault();
        }
        finally { updatingControllers = false; }
        UpdateControllerDetails();
    }

    private void ControllerSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (initialized && !updatingControllers && !exiting) UpdateControllerDetails();
    }

    private void UpdateControllerDetails()
    {
        LockedControllerSettingsNotice.Visibility = frame == null ? Visibility.Hidden : Visibility.Visible;
        var entry = SelectedController;
        var deviceLayout = entry?.Layout;
        var instances = entry is { IsArchived: false }
            ? devices.Where(d => d.LayoutId == entry.Layout.Id).ToArray() : [];
        if (!controllerInstances.SequenceEqual(instances))
        {
            var prior = SelectedInstance?.Path ?? (DevicePicker.SelectedItem as DeviceChoice)?.Path;
            controllerInstances = instances;
            ControllerInstancePicker.ItemsSource = instances;
            ControllerInstancePicker.SelectedItem = instances.FirstOrDefault(d => d.Path == prior) ?? instances.FirstOrDefault();
        }
        if (frame?.LayoutId == deviceLayout?.Id && frame?.DevicePath is { } runningPath &&
            !string.Equals(SelectedInstance?.Path, runningPath, StringComparison.OrdinalIgnoreCase))
            ControllerInstancePicker.SelectedItem = instances.FirstOrDefault(d =>
                string.Equals(d.Path, runningPath, StringComparison.OrdinalIgnoreCase));
        ControllerInstancePicker.Visibility = instances.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        ControllerInstancePicker.IsEnabled = LibraryEditable;
        CalibrationOrigin.Text = entry switch
        {
            null => "",
            { IsArchived: true } => "Archived calibration",
            { IsBuiltIn: true, IsCustomized: true } => "Custom calibration",
            { IsBuiltIn: true } => "Default calibration",
            _ => "Saved calibration"
        };
        UseControllerButton.Visibility = RecalibrateButton.Visibility = entry is { IsArchived: false }
            ? Visibility.Visible : Visibility.Collapsed;
        UseControllerButton.IsEnabled = RecalibrateButton.IsEnabled = LibraryEditable && instances.Length > 0;
        RestoreCalibrationButton.Visibility = entry is { IsArchived: true } or { IsBuiltIn: true, IsCustomized: true }
            ? Visibility.Visible : Visibility.Collapsed;
        RestoreCalibrationButton.Content = entry?.IsArchived == true ? "Restore controller" : "Restore default";
        RestoreCalibrationButton.IsEnabled = LibraryEditable;
        ForgetButton.Visibility = entry is { IsBuiltIn: false, IsArchived: false } ? Visibility.Visible : Visibility.Collapsed;
        ForgetButton.IsEnabled = LibraryEditable;
        CalibrationHelp.Text = entry == null ? "Choose a saved controller or add one."
            : !statusKnown ? "Checking converter status…"
            : entry.IsArchived ? "Restore this controller to use its saved profiles."
            : frame == null && instances.Length == 0 ? "Connect this controller to recalibrate."
            : "";
        CalibrationHelp.Visibility = CalibrationHelp.Text.Length == 0 ? Visibility.Hidden : Visibility.Visible;
        bool supported = entry is { IsArchived: false } && DesktopPreferences.SupportsVibration(deviceLayout?.Id);
        var active = supported && frame?.LayoutId == deviceLayout!.Id ? frame : null;
        bool enabled = supported && (active?.VibrationEnabled ?? preferences.VibrationEnabled(deviceLayout!.Id));
        GameVibration.Visibility = TestVibrationButton.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        GameVibration.IsEnabled = supported && statusKnown && !busy && !calibrating && !exiting;
        GameVibration.IsChecked = enabled;
        VibrationStatus.Text = !supported ? "Vibration is unavailable for this controller and connection."
            : active?.VibrationProblem is { Length: > 0 } problem ? problem
            : active != null ? ""
            : instances.Length == 0 ? "Connect this controller to test vibration."
            : frame != null ? "This setting applies when you start conversion with this controller."
            : "";
        VibrationStatus.Visibility = VibrationStatus.Text.Length == 0 ? Visibility.Hidden : Visibility.Visible;
        TestVibrationButton.IsEnabled = supported && LibraryEditable && instances.Length > 0;
        UpdateHidHideControls(entry);
    }

    private void UpdateHidHideControls(ControllerEntry? entry)
    {
        HidHideCard.Visibility = entry is { IsArchived: false } ? Visibility.Visible : Visibility.Collapsed;
        InstallHidHideButton.Visibility = Visibility.Collapsed;
        if (entry is not { IsArchived: false }) return;

        string id = entry.Layout.Id;
        var active = frame?.LayoutId == id ? frame : null;
        bool enabled = active?.HidHideEnabled ?? preferences.HidePhysicalControllerEnabled(id);
        HidePhysicalController.IsEnabled = LibraryEditable;
        HidePhysicalController.IsChecked = enabled;
        InstallHidHideButton.IsEnabled = LibraryEditable;
        if (enabled && frame == null && !hidHideRestartRequired && hidHideInstallation == HidHideInstallation.Missing)
            InstallHidHideButton.Visibility = Visibility.Visible;

        HidHideStatus.Text = active switch
        {
            { HidHideProblem: { Length: > 0 } problem } => problem,
            { HidHideActive: true } => "The selected physical controller is hidden.",
            { HidHideEnabled: true, Suspended: true } => "Hiding resumes after Windows wakes and input returns.",
            { HidHideEnabled: true, Connected: false } => "Waiting for this controller to reconnect.",
            { HidHideEnabled: true } => "Waiting for the first physical report before hiding.",
            _ when frame != null || !enabled => "",
            _ when hidHideRestartRequired => "Reconnect the controller or restart Windows to finish HidHide setup.",
            _ => hidHideInstallation switch
            {
                HidHideInstallation.Missing => "Install HidHide to enable device hiding.",
                HidHideInstallation.Unavailable => "HidHide is installed but unavailable. Restart Windows if it was just installed.",
                HidHideInstallation.Unknown when nextHidHideCheck != 0 => "Couldn't check the HidHide driver.",
                HidHideInstallation.Unknown => "Checking HidHide…",
                _ => ""
            }
        };
        HidHideStatus.Visibility = HidHideStatus.Text.Length == 0 ? Visibility.Hidden : Visibility.Visible;
        HidHideStatus.Foreground = (Brush)FindResource(active?.HidHideProblem is { Length: > 0 }
            || enabled && hidHideRestartRequired ? "Warning" : "SecondaryText");
    }

    private void HidePhysicalControllerChanged(object sender, RoutedEventArgs e)
    {
        if (!initialized || !LibraryEditable || !HidePhysicalController.IsEnabled ||
            SelectedController is not { IsArchived: false } entry) return;

        bool enabled = HidePhysicalController.IsChecked == true;
        if (enabled == preferences.HidePhysicalControllerEnabled(entry.Layout.Id)) return;
        TrySavePreference(() => preferences.SaveHidePhysicalController(entry.Layout.Id, enabled));
        nextHidHideCheck = 0;
        UpdateHidHideControls(entry);
    }

    private async Task RefreshHidHideInstallationAsync(long now)
    {
        if (now < nextHidHideCheck || exiting || !statusKnown || frame != null ||
            WorkspaceTabs.SelectedItem != ControllersTab || SelectedController is not { IsArchived: false } entry ||
            !preferences.HidePhysicalControllerEnabled(entry.Layout.Id)) return;

        hidHideInstallation = await Task.Run(HidHideSetup.Check);
        nextHidHideCheck = now + 1800;
    }

    private async void InstallHidHide(object sender, RoutedEventArgs e)
    {
        if (!LibraryEditable || InstallHidHideButton.Visibility != Visibility.Visible) return;

        await RunAction("Downloading and verifying HidHide…", "Couldn't install HidHide.", async () =>
        {
            using var reservation = EngineClient.ReserveStoppedConverter();
            hidHideInstallation = await Task.Run(HidHideSetup.Check);
            if (hidHideInstallation != HidHideInstallation.Missing) return;

            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            pendingSystemAction = attempt;
            try
            {
                int result = await HidHideSetup.InstallAsync(attempt.Token,
                    new Progress<string>(message => SetStatusContext(message)));
                hidHideInstallation = await Task.Run(HidHideSetup.Check);
                if (result is 3010 or 1641 || result == 0 && hidHideInstallation == HidHideInstallation.Unavailable)
                {
                    hidHideRestartRequired = true;
                    ShowWarning("Reconnect the controller or restart Windows to finish HidHide setup.");
                }
                else if (result == 0 && hidHideInstallation == HidHideInstallation.Ready)
                    ShowSuccess("HidHide installed. Reconnect your controller before conversion.");
                else if (result is 1602 or 1223)
                    ShowWarning("HidHide installation was canceled.");
                else
                    throw new InvalidOperationException($"HidHide setup returned exit code {result}. Driver status is {hidHideInstallation}.");
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                ShowWarning("Windows approval was canceled. Select Install HidHide to retry.");
            }
            catch (InvalidDataException ex)
            {
                ShowError("HidHide installer verification failed. Try the download again.", ex.ToString());
            }
            catch (HttpRequestException ex)
            {
                ShowError("Couldn't download HidHide. Check your connection.", ex.ToString());
            }
            finally
            {
                pendingSystemAction = null;
                nextHidHideCheck = 0;
            }
        });
    }

    private async void GameVibrationChanged(object sender, RoutedEventArgs e)
    {
        if (!initialized || !GameVibration.IsEnabled || busy || exiting ||
            SelectedController is not { IsArchived: false } entry || !DesktopPreferences.SupportsVibration(entry.Layout.Id)) return;

        string id = entry.Layout.Id;
        bool enabled = GameVibration.IsChecked == true;
        var active = frame?.LayoutId == id ? frame : null;
        if (enabled == (active?.VibrationEnabled ?? preferences.VibrationEnabled(id))) return;

        await RunAction("Updating vibration…", "Couldn't update vibration.", async () =>
        {
            if (active != null)
            {
                await ReadSession();
                if (frame?.SessionId != active.SessionId || frame.LayoutId != id)
                    throw new InvalidOperationException("The active controller changed. Select it and try again.");
                await engine.SetVibrationAsync(active.SessionId, enabled, lifetime.Token);
            }
            preferences.SaveVibration(id, enabled);
        });
    }

    private async void UseController(object sender, RoutedEventArgs e)
    {
        if (!LibraryEditable || SelectedInstance is not { } device) return;
        await RunAction("Selecting controller…", "Couldn't select the controller.", async () =>
        {
            await ReadSession();
            if (frame != null) throw new InvalidOperationException("Stop the converter before switching controllers.");
            SetDevices(await engine.DevicesAsync(lifetime.Token));
            var current = devices.FirstOrDefault(d => string.Equals(d.Path, device.Path, StringComparison.OrdinalIgnoreCase))
                ?? throw new IOException("The selected controller disconnected.");
            syncing = true;
            try { DevicePicker.SelectedItem = current; }
            finally { syncing = false; }
            SelectDeviceProfile(current);
            WorkspaceTabs.SelectedItem = ConverterTab;
        });
    }

    private async void RecalibrateController(object sender, RoutedEventArgs e)
    {
        if (!LibraryEditable || SelectedController is not { IsArchived: false } entry || SelectedInstance is not { } device) return;
        await OpenCalibration(entry, device.Path);
    }

    private async void TestVibration(object sender, RoutedEventArgs e)
    {
        if (!LibraryEditable || SelectedInstance is not { } device || device.LayoutId != DeviceLayout.Bluetooth85HF.Id) return;
        await RunAction("Testing vibration…", "Couldn't test vibration.", async () =>
        {
            await Task.Run(() => RumbleSurvey.PulseAsync(lifetime.Token, device.Path), lifetime.Token);
            ShowSuccess("Vibration test complete.");
        });
    }

    private async void RestoreCalibration(object sender, RoutedEventArgs e)
    {
        if (!LibraryEditable || SelectedController is not { } entry) return;
        string prompt = entry.IsArchived ? $"Restore {entry.Layout.DisplayName} and make its saved profiles available again?"
            : $"Restore the built-in calibration for {entry.Layout.DisplayName}? A copy of the current calibration will be kept.";
        if (MessageBox.Show(this, prompt, "Restore calibration", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await ChangeSavedController(entry, entry.IsArchived ? LayoutStore.RestoreArchived : LayoutStore.RestoreDefault, "Restoring controller…");
    }

    private async void ForgetController(object sender, RoutedEventArgs e)
    {
        if (!LibraryEditable || SelectedController is not { IsBuiltIn: false, IsArchived: false } entry) return;
        var answer = MessageBox.Show(this,
            $"Archive {entry.Layout.DisplayName}? Its profiles will be available again when you restore it.",
            "Forget controller", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        await ChangeSavedController(entry, LayoutStore.Forget, "Archiving controller…");
    }

    private Task ChangeSavedController(ControllerEntry entry, Action<ControllerEntry> mutate, string message) =>
        RunAction(message, "Couldn't update the saved controller.", async () =>
        {
            ReleasePreview();
            using (EngineClient.ReserveStoppedConverter()) mutate(entry);
            SetDevices(await engine.DevicesAsync(lifetime.Token));
            if (DevicePicker.SelectedItem is DeviceChoice device && device.LayoutId != layout.Id)
                SelectDeviceProfile(device, remember: !preferences.StartAutomatically);
            else
            {
                var activeLayout = DeviceLayout.Supported.FirstOrDefault(d => d.Id == layout.Id) ?? DeviceLayout.Resolve(DeviceLayout.Bluetooth85HF.Id);
                LoadProfiles(activeLayout.Id == layout.Id ? chosenProfile : null, activeLayout);
            }
            RefreshControllerLibrary(entry.Layout.Id);
            ShowSuccess("Saved controller updated.");
        });

    private void LoadWindowsStartup()
    {
        syncingWindowsStartup = true;
        try
        {
            StartWithWindows.IsChecked = WindowsStartup.IsEnabled;
            StartWithWindows.IsEnabled = true;
        }
        catch (Exception ex)
        {
            StartWithWindows.IsEnabled = false;
            ShowError("Couldn't read the Windows startup setting.", ex.ToString());
        }
        finally { syncingWindowsStartup = false; }
    }

    private void WindowsStartupChanged(object sender, RoutedEventArgs e)
    {
        if (!initialized || exiting || syncingWindowsStartup) return;
        SetStatusIssue(null);
        try { WindowsStartup.SetEnabled(StartWithWindows.IsChecked == true); }
        catch (Exception ex)
        {
            LoadWindowsStartup();
            ShowError("Couldn't change the Windows startup setting.", ex.ToString());
        }
    }

    private void StartMinimizedChanged(object sender, RoutedEventArgs e)
    {
        if (!initialized || exiting) return;
        SetStatusIssue(null);
        try { preferences.SaveStartMinimized(StartMinimized.IsChecked == true); }
        catch (Exception ex)
        {
            StartMinimized.IsChecked = preferences.StartMinimized;
            ShowSettingsSaveError(ex);
        }
    }
}
