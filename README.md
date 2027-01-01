# RemoteDeck

RemoteDeck is a local-Wi-Fi remote control, live screen, and file-transfer app for a Windows PC, accessed from a browser on another device. It serves its UI locally, authenticates devices with a pairing code and long-lived HTTP-only cookie, limits control to one client at a time, and injects only predefined mouse, keyboard, text, and media commands through `SendInput`.

## Download

Get the self-contained Windows x64 ZIP from [GitHub Releases](https://github.com/HannanSeyfi/RemoteDeck/releases/latest), extract the whole folder, and run `RemoteDeck.exe`. Keep `wwwroot` next to the executable. To update, exit RemoteDeck from the Windows tray before replacing the application files. Existing paired devices are remembered.

For a first installation, run the included `setup-firewall.ps1` from an elevated PowerShell prompt to allow trusted local-network connections. Run `install-startup.ps1` if you want RemoteDeck to start when you sign in. The scripts work both in an extracted release and in this source checkout.

## Build and run

The project targets `net10.0-windows` with Windows Forms for the tray icon. A supported .NET SDK is required. From this directory:

```powershell
dotnet build -c Release
dotnet run
```

Right-click the RemoteDeck tray icon and choose **Show connection details**. Open one of the displayed `http://<private-ip>:8765` addresses in a browser on a device connected to the same trusted Wi-Fi. Pair using the displayed eight-digit code.

Safari on iOS 12 can use the same RemoteDeck address for pairing, file transfers, and Live Screen. After updating, refresh the page to use your existing pairing. The browser can authenticate its WebSocket with a short-lived ticket when Safari omits the pairing cookie from the upgrade request.

If RemoteDeck shows **In use**, another tab already has control. Select **Take Control** to move control to this tab.

The process must run in the signed-in interactive Windows session. It is deliberately not a Windows Service and cannot control UAC's secure desktop or a higher-integrity administrator window.

## Live Screen

Open **Remote control** on a paired Android phone or iPad on the same Wi-Fi and tap **Live Screen**. The primary Windows display replaces the trackpad. Tap **Live Screen** again, or use the power icon in full screen, to stop streaming and return to the trackpad.

Open the gear menu and tap the speaker beside **Full Screen** to hear the default Windows playback device. The slider adjusts volume on the listening device. The Media buttons still change laptop volume. Tap the speaker again to stop. Listening starts off each session and stops when the screen locks or sharing ends.

### Touch gestures

| Gesture | Result |
| --- | --- |
| Tap and release | Primary click at the spot you tapped. Clicks follow the Windows primary mouse-button setting. |
| Hold for about one second | Right-click at the spot you held. |
| Move one finger on the image | Drag with the primary mouse button held. |
| Pinch anywhere | Zoom around the pinch point. |
| Swipe with two fingers | Scroll the Windows app at the fitted size. Pan the view when zoomed or using **Fill**. |
| Swipe with two fingers while **Lock View** is on | Scroll the Windows app while keeping the current zoom and position fixed. Unlock the view to pinch or pan again. |

### Viewer controls

- Tap the gear to show or retract the icon toolbar. Drag the gear to uncover part of the screen. RemoteDeck remembers its position in that browser. You can also move it with the arrow keys while it has keyboard focus.
- Use the monitor icon to pick a connected Windows display. Touch input follows the selected display.
- Tap the four-corners icon for **Full Screen**. Tap the exit icon to return to the inline viewer. Rotate the device or use **Rotate** in the full-screen toolbar to turn the image sideways while holding it in portrait. Browsers that lack system full screen use the available browser viewport.
- **Fit** shows the entire Windows display. **Fill** covers the viewer and can crop the edges. **Reset Zoom** returns to the fitted display.
- The keyboard icon opens a text field for typing into the focused Windows app. The grid icon shows the mouse buttons, drag toggle, media controls, and keys. The speedometer opens **Touch Speed** to adjust drag smoothing and scroll speed. Move it toward **Steady** for more smoothing.
- The **Trackpad** icon opens the relative trackpad below the live image in both the inline and full-screen viewers. The live image stays touch-interactive. Use **Pointer speed** to adjust the trackpad, and tap the icon again to hide it.

### Stream quality and frame rate

- The signal-bars icon opens **Stream quality**. **Auto** starts at 720p and adjusts to connection conditions and screen activity. **720p** and **1080p** set resolution ceilings and preserve the display's aspect ratio. A zoomed crop can use its original pixels, so both presets can look identical when the crop fits within 720p.
- The film-strip icon opens **Frame rate**. **Up to 60 fps** is the default. Choose **Up to 15 fps**, **Up to 30 fps**, or **Auto** if you prefer. **Auto** goes up to 30 fps. The browser remembers your selection, including **Auto**. Actual frame rates depend on screen activity, capture and decoding speed, and the connection.
- RemoteDeck sends compressed JPEG updates for changed screen areas and can send a sharper crop when you zoom in. The stream waits for the browser to acknowledge each update before sending the next one.

The Windows tray indicates when sharing is active. Use **Stop Live Screen** there to end sharing from the laptop. Sharing pauses on the Windows lock screen and secure desktop and resumes when the normal desktop is available.

## Transfer files

Both devices must be on the same trusted local network. Open RemoteDeck in the device's browser and pair as usual, then select **Files**.

- **Device → laptop:** tap **Choose files**, select one or more files, or drag files onto the upload area from a desktop browser. Files upload one at a time with progress, transfer speed, cancel, and retry. Keep the page open until each file says **Sent**. Files are saved under the Windows Downloads folder in `RemoteDeck\Received`. Right-click the laptop's tray icon and choose **Open received files** to open it.
- **Laptop → device:** right-click the RemoteDeck tray icon, choose **Send files to device**, select the paired device, and choose files in the Windows picker. The app prepares a private copy in the background and notifies you when it is ready. Files appear automatically in that device's **From laptop** list. Tap **Download**; the browser handles download progress and the save location.

Files can be up to **10 GB each** (10 GiB). Uploads stream to disk, support empty files and Unicode filenames, and rename duplicate filenames instead of overwriting them. Interrupted uploads are discarded; **Retry** starts the file again. Downloads support HTTP byte ranges for browsers that resume interrupted downloads. A browser may limit transfers while its page is closed, backgrounded, or the device is asleep.

Outgoing files are available only to the selected paired device, expire after 24 hours, and survive application restarts. They are snapshots: changing or deleting the original does not change the shared copy. Dismiss a file with **×** on the device, or use **Stop sharing all files** in the tray menu. These actions remove only RemoteDeck's outgoing copies. The app stores these copies in `%LOCALAPPDATA%\RemoteDeck\Outgoing`; allow enough disk space for them. Received files remain until you remove them yourself.

The tray's **Enable file transfers** checkbox controls file transfers independently of remote control. Revoking a device blocks its new file requests immediately; uploads also recheck authorization while streaming. A download that has already started may finish after disabling transfers or revoking a device. File transfers do not take the single remote-control slot.

## Publish

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -o .\publish
```

The whole `publish` directory is required because the browser assets are deployed under `wwwroot`.

After publishing, run `.\setup-firewall.ps1` from an elevated PowerShell prompt. It removes the development rule and creates a rule restricted to TCP 8765, Private networks, the LocalSubnet, and the published executable. The same port serves file transfers; no additional firewall rule is needed.

## Start automatically with Windows

Run `.\install-startup.ps1` after publishing. It creates a shortcut to `publish\RemoteDeck.exe` in the current user's Windows Startup folder. RemoteDeck then starts when that user signs in; it does not run before sign-in. Keep the project and `publish` directory at the same location so the shortcut remains valid. To disable automatic startup, remove `RemoteDeck.lnk` from the Startup folder (`Win+R`, then `shell:startup`).

## Security boundaries

Use only on a trusted Private home network. RemoteDeck uses unencrypted HTTP and WebSocket traffic. Never expose port 8765 through the router. Revoke all devices from the tray menu if a paired device is lost. Trusted-device hashes are stored in `%LOCALAPPDATA%\RemoteDeck\trusted-devices.json`.

Only paired devices can use the file endpoints. Upload and dismiss requests require a custom same-origin header, cross-origin requests are rejected, and uploaded files stay outside `wwwroot`. Unsafe Windows filenames and path traversal are rejected. Downloads use opaque IDs and attachment responses; browsers cannot browse the laptop's disk. Received files are never opened or executed automatically.

The application does not execute shell commands, accept arbitrary remote file paths, load external JavaScript, or synchronize clipboards. Live Screen requires the active paired controller. Screen images, file contents, and pairing cookies travel over **unencrypted HTTP/WebSocket**. Use RemoteDeck on your trusted private network.

## Verify changes

```powershell
dotnet build -c Release
dotnet run --project tests\RemoteDeck.IntegrationTests -c Release
```

The integration runner starts an isolated loopback server and uses generated files and separate pairing data under `artifacts\tests`. It checks WebSocket ticket authentication, device handoff, uploads and downloads byte-for-byte, per-device access, Windows filename validation, duplicate handling, cancellation, partial-file cleanup, range downloads, restart persistence, disabling transfers, and device revocation. It does not send mouse or keyboard commands or change your real paired devices.

For a Live Screen smoke test, use the running Windows tray app and a paired phone or tablet:

1. Turn Live Screen on and check tap, hold, drag, and keyboard input on the Windows display.
2. Zoom and pan, then turn on **Lock View** and check that two-finger swipes scroll without moving the view.
3. Switch displays and check that clicks land on the selected monitor.
4. Enter full screen, rotate the view, and try **Fit** and **Fill**. Drag the gear, reload the app, and verify that its position is restored.
5. Open **Trackpad** while Live Screen is on. Move the pointer from the trackpad and tap the live image to check both types of input. Repeat in full screen.
6. Change stream quality and frame rate. Reload to verify that the browser remembers the frame-rate choice, then turn Live Screen off to return to the trackpad.
