# RemoteDeck

RemoteDeck is a local-Wi-Fi remote control and file-transfer app for a Windows PC, accessed from a browser on another device. It serves its UI locally, authenticates devices with a pairing code and long-lived HTTP-only cookie, limits control to one WebSocket at a time, and injects only predefined mouse, keyboard, text, and media commands through `SendInput`. The touchpad gestures and Files tab work with touchscreen browsers, including phones and tablets.

## Download

Get the Windows x64 ZIP from [GitHub Releases](https://github.com/HannanSeyfi/RemoteDeck/releases/latest), extract the whole folder, and run `RemoteDeck.exe`. Keep `wwwroot` next to the executable. Existing paired devices are remembered when updating.

For a first installation, run the included `setup-firewall.ps1` from an elevated PowerShell prompt to allow trusted local-network connections. Run `install-startup.ps1` if you want RemoteDeck to start when you sign in. The scripts work both in an extracted release and in this source checkout.

## Build and run

The project targets `net10.0-windows` with Windows Forms for the tray icon. A supported .NET SDK is required. From this directory:

```powershell
dotnet build -c Release
dotnet run
```

Right-click the RemoteDeck tray icon and choose **Show connection details**. Open one of the displayed `http://<private-ip>:8765` addresses in a browser on a device connected to the same trusted Wi-Fi. Pair using the displayed eight-digit code.

The process must run in the signed-in interactive Windows session. It is deliberately not a Windows Service and cannot control UAC's secure desktop or a higher-integrity administrator window.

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

Use only on a trusted Private home network. The first version uses HTTP/WebSocket rather than encrypted HTTPS/WSS, so traffic is not suitable for shared Wi-Fi. Never expose port 8765 through the router. Revoke all devices from the tray menu if a paired device is lost; trusted-device hashes are stored in `%LOCALAPPDATA%\RemoteDeck\trusted-devices.json`.

Only paired devices can use the file endpoints. Upload and dismiss requests require a custom same-origin header, cross-origin requests are rejected, and uploaded files stay outside `wwwroot`. Unsafe Windows filenames and path traversal are rejected. Downloads use opaque IDs and attachment responses; browsers cannot browse the laptop's disk. Received files are never opened or executed automatically.

The application does not execute shell commands, accept arbitrary remote file paths, load external JavaScript, synchronize clipboards, or provide screen streaming. File contents and pairing cookies are still sent over **unencrypted HTTP**. Use this release only on your trusted private network, including for file transfers.

## Verify changes

```powershell
dotnet build -c Release
dotnet run --project tests\RemoteDeck.IntegrationTests -c Release
```

The integration runner starts an isolated loopback server and uses generated files and separate pairing data under `artifacts\tests`. It checks uploads and downloads byte-for-byte, authentication, per-device access, Windows filename validation, duplicate handling, cancellation, partial-file cleanup, range downloads, restart persistence, disabling transfers, and device revocation. It does not control the mouse or keyboard or change your real paired devices.
