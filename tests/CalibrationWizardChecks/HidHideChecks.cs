using System.IO;
using System.Text;
using System.Text.Json;
using D2XPad.Desktop;
using D2XPad.Live;

internal static class HidHideChecks
{
    public static void Run(string directory)
    {
        Preferences(directory);
        Ownership();
        DriverReplies();
        InstallerChecks();
        Console.WriteLine("Passed HidHide opt-in, selected-instance ownership, independent rules, recovery and installer rejection checks.");
    }

    private static void Preferences(string directory)
    {
        const string variable = "D2XPAD_DESKTOP_SETTINGS";
        string? original = Environment.GetEnvironmentVariable(variable);
        string file = Path.Combine(directory, "hid-hide-preferences.json");
        Environment.SetEnvironmentVariable(variable, file);
        try
        {
            var fresh = new DesktopPreferences();
            Expect(!fresh.HidePhysicalControllerEnabled("first") && !fresh.HidePhysicalControllerEnabled("second"),
                "A fresh install must leave physical hiding off for every layout.");

            File.WriteAllText(file, """{"Profile":"legacy","RememberProfile":false,"StartMinimized":true}""");
            var legacy = new DesktopPreferences();
            Expect(!legacy.HidePhysicalControllerEnabled("first") && legacy.StartMinimized && legacy.ReadProfile() == "legacy",
                "Older settings must leave hiding off and preserve the existing profile and launch behavior.");
            legacy.SaveHidePhysicalController("first", true);
            var reopened = new DesktopPreferences();
            Expect(reopened.HidePhysicalControllerEnabled("first") && !reopened.HidePhysicalControllerEnabled("second"),
                "Enabling hiding for one layout must not enable it for another controller layout.");
            reopened.SaveHidePhysicalController("first", false);
            Expect(!new DesktopPreferences().HidePhysicalControllerEnabled("first"),
                "Disabling physical hiding must survive reopening settings.");
        }
        finally { Environment.SetEnvironmentVariable(variable, original); }
    }

    private static void Ownership()
    {
        const string selected = @"HID\VID_2DC8&PID_2067\selected";
        const string sameModel = @"HID\VID_2DC8&PID_2067\other";
        const string newDevice = @"HID\VID_1234&PID_5678\new";
        const string live = @"\Device\HarddiskVolume3\D2XPad\D2XPad.Live.exe";
        const string desktop = @"\Device\HarddiskVolume3\D2XPad\D2XPad.exe";
        const string anotherApp = @"\Device\HarddiskVolume3\Other\Remapper.exe";

        var owned = HidHideOwnership.Plan(selected, [desktop, live], [sameModel], [desktop.ToUpperInvariant()], filterActive: true);
        Expect(owned.AddedDevice == selected && owned.AddedApplications.SequenceEqual([live]),
            "Only the selected instance and newly allowed D2XPad executable may be owned by this session.");
        var hiddenAfterIndependentChange = new[] { sameModel, selected.ToUpperInvariant(), newDevice };
        var allowedAfterIndependentChange = new[] { desktop, live, anotherApp };
        Expect(owned.RestoreHiddenDevices(hiddenAfterIndependentChange).SequenceEqual([sameModel, newDevice]) &&
            owned.RestoreAllowedApplications(allowedAfterIndependentChange).SequenceEqual([desktop, anotherApp]),
            "Stop and crash recovery must preserve a same-model controller and independently added rules.");

        var existing = HidHideOwnership.Plan(selected, [desktop, live], [selected.ToUpperInvariant(), sameModel],
            [desktop, live], filterActive: true);
        Expect(existing.AddedDevice == null && existing.AddedApplications.Length == 0 &&
            existing.RestoreHiddenDevices([selected, sameModel]).SequenceEqual([selected, sameModel]),
            "An independently hidden selected controller must remain hidden after our session ends.");
        Expect(owned.RestoreHiddenDevices([sameModel]).SequenceEqual([sameModel]) &&
            owned.RestoreAllowedApplications([desktop]).SequenceEqual([desktop]),
            "Recovery after only some writes completed must tolerate missing additions.");
        var restored = owned.RestoreHiddenDevices(hiddenAfterIndependentChange);
        Expect(owned.RestoreHiddenDevices(restored).SequenceEqual(restored),
            "Repeating recovery must preserve its already restored result.");

        var temporary = HidHideOwnership.Plan(selected, [desktop, live], [], [], filterActive: false);
        Expect(temporary.AddedDevice == selected && temporary.TemporaryActivationDevice == selected &&
            temporary.CanRestoreInactive([selected]) && temporary.CanRestoreInactive([]),
            "A temporarily activated empty filter must be eligible to return to its inactive state.");
        Expect(!temporary.CanRestoreInactive([selected, sameModel]) &&
            temporary.RestoreHiddenDevices([selected, sameModel]).SequenceEqual([sameModel]),
            "A device hidden by another application during conversion must survive recovery and keep the filter active.");
        Expect(!owned.CanRestoreInactive([]) && !existing.CanRestoreInactive([selected]),
            "A filter already enabled before conversion must stay enabled.");

        bool rejected = false;
        try { HidHideOwnership.Plan(selected, [desktop, live], [sameModel], [], filterActive: false); }
        catch (InvalidOperationException) { rejected = true; }
        Expect(rejected, "Activating an inactive filter must not activate a rule for another controller.");

        string oldJournal = JsonSerializer.Serialize(new { AddedDevice = selected, AddedApplications = new[] { live } });
        var legacy = JsonSerializer.Deserialize<HidHideOwnership>(oldJournal);
        Expect(legacy is { TemporaryActivationDevice: null } && !legacy.CanRestoreInactive([selected]) &&
            legacy.RestoreHiddenDevices([selected]).Length == 0,
            "A recovery record from before automatic filter activation must still remove its own additions.");
    }

    private static void DriverReplies()
    {
        const string first = @"HID\VID_2DC8&PID_2067\first";
        const string second = @"HID\VID_1234&PID_5678\second";
        byte[] padded = Encoding.Unicode.GetBytes($"{first}\0{second}\0\0\0\0");
        Expect(HidHideDriver.DecodeList(padded).SequenceEqual([first, second]) &&
            HidHideDriver.DecodeList([0, 0]).Length == 0,
            "Legacy HidHide list padding must not create spurious hidden devices or applications.");
    }

    private static void InstallerChecks()
    {
        const string digest = "F4BBBCB82E6258641B887C74BC81C4C5F66E4AA811808DFC304347687B7605F6";
        const string publisher = "Nefarius Software Solutions e.U.";
        HidHideSetup.VerifyInstallerMetadata(1_000_000, digest.ToLowerInvariant(), true, publisher);
        Reject(() => HidHideSetup.VerifyInstallerMetadata(0, digest, true, publisher), "An empty download must be rejected.");
        Reject(() => HidHideSetup.VerifyInstallerMetadata(16 * 1024 * 1024 + 1, digest, true, publisher),
            "An oversized download must be rejected.");
        Reject(() => HidHideSetup.VerifyInstallerMetadata(1_000_000, new string('0', 64), true, publisher),
            "A trusted signer cannot substitute a payload outside the pinned release.");
        Reject(() => HidHideSetup.VerifyInstallerMetadata(1_000_000, digest, false, publisher),
            "A matching hash must not bypass Windows signature verification.");
        Reject(() => HidHideSetup.VerifyInstallerMetadata(1_000_000, digest, true, "Another publisher"),
            "An unrelated trusted publisher must be rejected.");
        Reject(() => HidHideSetup.VerifyInstallerMetadata(1_000_000, digest, true, null),
            "Missing publisher information must be rejected.");

        static void Reject(Action verify, string message)
        {
            bool rejected = false;
            try { verify(); }
            catch (InvalidDataException) { rejected = true; }
            Expect(rejected, message);
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
