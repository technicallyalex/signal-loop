# Signal Loop

Signal Loop measures the end-to-end playback delay of your Windows audio setup. Run a test from the desktop app or use a Stream Deck key for a live readout.

## Install

Run `SignalLoop-<version>-Setup.msi`. For a new installation, Setup checks both components. Uncheck any component you want to skip, then select **Install**.

| Component | What you get |
| --- | --- |
| **Signal Loop desktop app** | Measure playback delay and inspect your audio setup. |
| **Stream Deck plug-in** | A key that starts and stops measurements and shows the delay. Setup includes the background measurement engine for plug-in-only use. |

Install Elgato Stream Deck before choosing the plug-in. When Setup finishes, approve the import in Stream Deck. To finish the import later, open **Install Signal Loop Stream Deck plug-in** from the Start menu. Rerun the same MSI and choose **Change components** to add or remove a component. After removing the plug-in component, remove the imported plug-in in Stream Deck if you no longer want it there. [Elgato plug-in installation](https://docs.elgato.com/streamdeck/sdk/v1/introduction/distribution/)

## Windows desktop app

1. Launch **Signal Loop** from the Start menu.
2. Choose your playback output, playback mode, and measurement mic. Place the mic close to the speaker or earcup and start at a comfortable output level.
3. Select **Start test** to see the live delay and recent readings. Signal Loop plays a short test sound about every 1.2 seconds. **Audio details** shows the settings Windows used for both devices.

Under **Settings → Appearance**, choose **Light**, **Dark**, or **System**. System follows the Windows app appearance while Signal Loop is open.

Drag the top of the CRT frame to move the window. The orange power switch closes Signal Loop and stops any running test.

The desktop app saves its device selections in your Windows user profile. The oscilloscope-style graph shows the last 12 chirp attempts, newest at right. A dashed lead-in from 0 ms shows the start while the first attempts are on-screen. Dots mark measured samples, with gaps for missed attempts. Signal Loop keeps the last graph and metrics visible after stopping.

## Stream Deck

1. Select **Stream Deck plug-in** in Setup and approve the import. Updates keep the existing action ID so key assignments carry over.
2. Select the **System Audio Latency** key under **Signal Loop** in Stream Deck. The playback output, microphone, and playback path are at the top, followed by the live delay and test controls.
3. Press the key or select **Start test** to start measuring. Press again to stop. All visible keys mirror the same live reading. If you installed the desktop app, **Open desktop app** opens the graph and audio details.
4. New keys use shared Signal Loop settings, which start with the Windows default devices. Change a device or choose **Save to this key** to save separate settings for that key. Previously configured keys keep their device choices.

Choose **Dark** or **Light** under **Key theme** to change both the settings panel and the key face. The preview mirrors the key.

Leaving a Stream Deck page ends a test started by its key. A test started in the desktop app continues until you stop it or close the app.

The measurement runs from submitting the chirp to the selected Windows playback stream to detecting it in the microphone signal using WASAPI capture timestamps. It includes the selected playback path, sound travel to the mic, and any microphone processing or timestamp error. For a physical output's direct playback path, select that device. To include Wave Link processing, choose the virtual playback input that Wave Link routes to the output you are listening to. [Microsoft latency measurement](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/low-latency-audio#measurement-tools)

In the desktop app, **Audio details** shows the sample rate, bit depth, encoding, channels, buffer size, and processing interval for playback and capture. The Windows shared format appears when Windows exposes it. [Microsoft audio buffer documentation](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-iaudioclient-getbuffersize)

## Playback paths

- **Standard (shared)** uses normal Windows playback. Other apps can keep playing through the same output.
- **Low latency (shared)** tries the shortest shared processing interval the device supports. If the test can’t start, pause audio in other apps or choose Standard.
- **Exclusive (low latency)** reserves the output and tries its shortest supported device interval. Other apps may go quiet. Start at low volume.

Stop the measurement to release the output and microphone. If Windows disconnected another app's shared audio session during the exclusive test, resume playback in that app or reopen it so it can reconnect. [Microsoft documentation on session recovery](https://learn.microsoft.com/en-us/windows/win32/coreaudio/recovering-from-an-invalid-device-error)

Use the same microphone and placement to compare paths. The key displays the acoustic measurement for the chosen path. Driver-reported periods are used to open streams. [Microsoft documentation on shared and exclusive playback](https://learn.microsoft.com/en-us/windows/win32/coreaudio/exclusive-mode-streams)

If the key shows **No signal**, check that you can hear the test sound, then move the microphone closer. If the microphone uses voice isolation or noise suppression, try a microphone that can pick up the test sound. Use **Refresh devices** after reconnecting a device. Signal Loop processes microphone samples in memory during the test.

## Build and update

The desktop app requires 64-bit Windows 10 or 11 and .NET Framework 4.8. The companion requires Stream Deck 6.4 or newer.

Run `.\build-desktop.ps1` to compile both apps and create the MSI and its SHA-256 file. The build uses WPF for the Windows UI and shares the C# WASAPI engine with the plug-in. Place the [WiX 3.14.1 binaries](https://github.com/wixtoolset/wix3/releases/tag/wix3141rtm) in `build/tools/wix314`, or pass the binaries folder with `-WixDirectory`. Run `.\build.ps1` for the plug-in package alone. Run `.\build\local.audio.latency.sdPlugin\AudioLatency.exe --devices` to check active inputs and outputs.

The MSI is the unified release download. The separate `.streamDeckPlugin` file can reinstall the key through Stream Deck on a PC with a Signal Loop measurement engine already installed. GitHub Actions builds the MSI and checksum and exercises all three component selections on Windows.

To build an update, increment the version in `plugin/manifest.json` and rebuild. Keep the newer installer and its SHA-256 file together.

- In the desktop app, open **Settings → Updates**.
- In Stream Deck, select the Signal Loop key and expand **Updates**. This also works with a plug-in-only installation.

Select **GitHub access…** and enter a fine-grained token scoped to `technicallyalex/signal-loop` with **Contents** set to **Read-only**. Your GitHub account must have access to the private repository. Windows protects the saved token for your account. **Check for updates** reads the private GitHub Releases feed. The desktop app checks when it opens unless you turn off **Check when Signal Loop opens**. [Create a fine-grained token](https://github.com/settings/personal-access-tokens/new)

Select **Install update** to download and verify the installer and checksum. Setup asks for confirmation before installing. To install a downloaded copy manually, use **Choose an installer…** with the MSI and its `.sha256` file in the same folder. Stop any active test before installing. Windows Setup keeps your settings.

For release candidates, publish a GitHub prerelease tagged `vX.Y.Z-rc.N` with `SignalLoop-X.Y.Z-Setup.msi` and its matching `.sha256` file. Increase the MSI version for each update you want earlier builds to discover.

If Setup includes the Stream Deck plug-in, approve the new package in Stream Deck. If you skipped that prompt, choose **Check for updates** and then **Update plug-in** in the key settings to reopen it. Keep the plug-in and action UUIDs to retain existing key assignments.
