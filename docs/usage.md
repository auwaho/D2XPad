# Using D2XPad

D2XPad runs on Windows x64 and requires the .NET 10 Desktop Runtime. Extract the complete ZIP to a folder you can write to and open `D2XPad.exe`. Windows may ask for permission to start the HIDMaestro driver host when you start conversion. [Download the .NET 10 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

## Start conversion

1. Connect your controller over USB or pair it in Windows Bluetooth settings. On **Converter**, the **Device** card shows the selected physical input. For a controller without a saved or built-in layout, complete **Controllers → Add controller** first.
2. Choose a profile and select **Start conversion**. In the input tester, use **Physical input** to check the controls before mapping and **Xbox output** to check the virtual Xbox Series X|S. Press and release a button or move a stick to get the first physical reading.
3. In the game, use the virtual Xbox controller. If the game sees both devices or responds twice, select the virtual controller in the game or [hide the physical controller](#hide-the-physical-controller).

You can switch compatible profiles while conversion is running. Release held controls after the switch. If the controller disconnects, leave conversion running and reconnect the same device. Release the controls to resume input on the existing virtual controller.

The input tester keeps its selected source when you switch tabs, open calibration or reconnect the controller.

The status bar shows one message at a time and gives errors priority over warnings and confirmations. Confirmations disappear after a few seconds. When an error has technical details, use **Copy details** to copy the full diagnostic or hover over the message to read it.

Closing the window keeps conversion running in the system tray. Click the **D2X** tray icon to reopen it. **Stop conversion** releases the virtual controller, and **Exit D2XPad** in the tray menu closes the app.

In **Settings → App**, **Start with Windows** launches D2XPad when you sign in. **Start minimized in the tray** keeps the main window hidden on startup. Both options are off by default. D2XPad remembers the last selected profile for each controller layout.

If you move the portable app, turn on **Start with Windows** again from the new location to update the startup path.

## Start conversion without repeated Windows approval

With conversion stopped, open **Settings → Conversion service → Install service** and approve the Windows prompt. The optional Windows service starts automatically after a restart. **Start conversion** uses the running service without another approval prompt. The service is available to the Windows account that installed it.

Use **Remove service** in the same section to uninstall it. Windows requests approval for removal. Subsequent manual starts use the portable driver host and can prompt for approval again. To update the service, remove it and then install it from the new D2XPad package.

## Start conversion automatically

Select a controller and profile, install the conversion service, and enable **Settings → App → Start conversion automatically**. This option is off by default. It applies each time D2XPad starts, including launches with the main window hidden in the tray. The three startup options can be used independently.

D2XPad waits for the selected controller and uses its last profile. The **Waiting for controller** status appears while the device is offline. The virtual Xbox is created when that controller connects. Automatic startup uses the installed service, so it never opens a Windows approval prompt.

**Stop conversion** cancels the wait or releases an active virtual Xbox for this app launch. Use **Start conversion** to resume, even if the saved controller is still offline. **Exit D2XPad** also cancels the wait and releases the virtual controller. If the physical controller disconnects during an active conversion, D2XPad keeps the Xbox on the same slot in a neutral state until the controller returns.

## Hide the physical controller

With conversion stopped, select the controller in **Controllers** and enable **Hide physical controller during conversion**. This option is off by default. If HidHide is missing, choose **Install HidHide**. The official installer is downloaded on request. Windows asks for administrator approval, and setup may require a reconnection or restart.

Start conversion and press and release a control to send a physical report. D2XPad hides the selected physical HID device while it reads that controller. **Stop conversion**, disconnecting and exiting release the session's rule. If the controller reconnects during conversion, D2XPad hides it again after input resumes. A recovery process releases the rule if the converter crashes.

Open the game after hiding takes effect. An already running game may need to be reopened. Some programs using Raw Input can still see the physical device. A gamepad hidden by a rule you created in HidHide remains subject to that rule. [HidHide troubleshooting](https://docs.nefarius.at/projects/HidHide/FAQ/#i-hid-my-device-but-the-application-can-still-see-it)

## Built-in 85HF profiles

A fresh install selects `default` for the Bluetooth 85HF and also includes `southpaw-buttons`. Standard inputs pass through in both profiles.

| Profile | L4 | R4 | PL | PR |
| --- | --- | --- | --- | --- |
| `default` | LB | RB | A | B |
| `southpaw-buttons` | RB | LB | B | A |

## Edit a profile

On **Converter**, select a profile and choose **Edit profile**. The **Profile editor** holds your **Mappings** and **Sticks** changes in one draft. **Save and apply** updates a saved profile and applies both sets of changes together. Enter a new name and choose **Save copy and apply** to create a separate profile from a built-in or saved one. You can edit and save while conversion is stopped. While conversion is running, the updated profile applies to the existing virtual Xbox controller.

### Edit mappings

On **Mappings**, select a standard input or a named extra button and pick an Xbox action before selecting **Add**. Add several actions to send them together. For example, assign **RT** at 100% and **Left stick up** at 75% to one paddle. **Strength** scales analog outputs.

![D2XPad Profile editor on the Mappings tab](images/input-mappings.png)

**Clear actions** disables Xbox output for the selected input. **Undo clear** brings back the actions and strengths from immediately before the clear. **Reset changes** restores the open profile's actions for that input. A customized standard input also offers **Use default** to restore its standard Xbox action.

### Set stick deadzones

On **Sticks**, use the two handles to set the inner and outer thresholds for each physical stick. The default range is 0%–100%. The handles keep at least 1% of active travel between them. The previews distinguish the inner and outer zones and show the physical position and the result of the current draft as you move the sticks. Save the profile to apply the settings to conversion.

For a shifted center or uneven travel, use **Controllers → Recalibrate** to measure the resting position and endpoints. Recalibration updates the controller layout used by its profiles. Deadzones are saved in individual profiles.

### Manage profile files

**Import profile** adds a profile file to the catalog. A profile for another saved controller appears when you select that controller. **Delete profile** removes a saved profile after confirmation and keeps a `.bak` that you can import again.

## Add another controller

The built-in layout supports the 8BitDo Ultimate 3C+ Wireless in the Bluetooth mode identified by Windows as **85HF** (VID/PID `2DC8:2067`). Other controllers can be candidates for calibration when their USB or Bluetooth mode exposes a physical HID gamepad or joystick collection with one input report format. Unnumbered reports qualify. The 8BitDo Ultimate 2C is unverified and has no built-in layout.

On a fresh install with an Ultimate 2C, **Controllers** lists the built-in **8BitDo 85HF** layout. It shows **Disconnected** when that controller is absent. The `default` and `southpaw-buttons` presets belong to the 85HF layout. Use **Add controller** to see whether the connected 2C is eligible for calibration. Saving a 2C layout adds a separate `<controller name> · default` profile for that layout. Vibration is currently available only on the Bluetooth 85HF.

1. Connect the controller in the mode you intend to use and open **Controllers → Add controller**.
2. Record two resting samples, then follow the prompts for the standard controls. The wizard steps through sticks, triggers, D-pad and buttons, including Guide. You can continue straight to **Test layout** or add only the extra buttons you want to map. For each independently reported extra you want to add, enter a unique name of up to six uppercase English letters or digits, select **Add button** and follow the prompts.
3. Select **Test layout** and check sticks, D-pad, buttons and both triggers. Select **Save layout** when the measurements look right. With conversion stopped, select the saved controller in **Controllers** and choose **Set as input** below the list. If multiple devices share the selected layout, choose the connected device from the picker above the button.

The wizard can skip a missing control. Calibrated standard controls start with their corresponding Xbox actions. Named extras start unassigned and are available in every profile for that layout. Controls split across collections or report IDs cannot be combined. An extra button that the controller firmware reports as a copy of a standard button shares that button's mapping.

With conversion stopped, use **Recalibrate** to update a saved layout. **Forget controller** archives a learned layout and retains its profiles for **Restore controller**.

![Controllers tab with the Bluetooth 85HF selected](images/controllers.png)

## Vibration

The current vibration output targets the verified Bluetooth 85HF. **Controllers → Enable vibration** forwards the left and right grip motor commands and is enabled by default for that layout. To check the physical motors independently, stop conversion and select **Test vibration**.

## Back up profiles and layouts

| Data | Default location |
| --- | --- |
| Saved mapping profiles and backups | `profiles\` beside `D2XPad.exe` |
| Learned and customized controller layouts | `%LOCALAPPDATA%\D2XPad\layouts\` |
| Desktop settings and remembered selections | `%LOCALAPPDATA%\D2XPad\desktop.json` |

Keep a copy of the `profiles` directory when replacing the app. A profile for a calibrated controller needs its matching layout on the destination installation.

[Architecture](architecture.md)
