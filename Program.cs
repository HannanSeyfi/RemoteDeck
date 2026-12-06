using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Diagnostics;
using RemoteDeck;

var mutex = new Mutex(true, "RemoteDeck.SingleInstance", out var firstInstance);
if (!firstInstance) return;
ApplicationConfiguration.Initialize();

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
});
builder.WebHost.ConfigureKestrel(options => { options.ListenAnyIP(8765); options.Limits.MaxRequestBodySize = 16 * 1024; });
builder.Services.AddSingleton<PairingService>();
builder.Services.AddSingleton<WindowsInputService>();
builder.Services.AddSingleton<RemoteDeckState>();
builder.Services.AddSingleton<LiveScreenService>();
builder.Services.AddSingleton<FileTransferOptions>();
builder.Services.AddSingleton<FileTransferService>();
builder.Services.AddHostedService(services => services.GetRequiredService<FileTransferService>());
var app = builder.Build();
var controllerGate = new SemaphoreSlim(1, 1);

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self' ws: wss:; img-src 'self' data: blob:; frame-ancestors 'none'";
    await next();
});
app.UseDefaultFiles(); app.UseStaticFiles();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.MapFileTransfers();
app.MapGet("/ws/live-screen", (HttpContext context, LiveScreenService live) => live.HandleAsync(context));

app.MapGet("/api/status", (HttpContext context, PairingService pairing, RemoteDeckState state) => Results.Ok(new
{
    paired = pairing.IsValid(context.Request.Cookies["rd_token"]), computerName = Environment.MachineName, enabled = state.Enabled,
    fileTransfersEnabled = state.FileTransfersEnabled
}));
app.MapPost("/api/pair", (PairRequest request, HttpContext context, PairingService pairing) =>
{
    if (!pairing.TryPair(request.Code ?? "", request.DeviceName ?? "", out var token)) return Results.Unauthorized();
    context.Response.Cookies.Append("rd_token", token, new CookieOptions { HttpOnly = true, Secure = false, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = TimeSpan.FromDays(90), IsEssential = true });
    return Results.Ok(new { paired = true });
});
app.MapGet("/ws", async (HttpContext context, PairingService pairing, WindowsInputService input, RemoteDeckState state, LiveScreenService live) =>
{
    if (!state.Enabled) { context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable; return; }
    if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
    var device = pairing.GetDevice(context.Request.Cookies["rd_token"]);
    if (device is null) { context.Response.StatusCode = 401; return; }
    var origin = context.Request.Headers.Origin.ToString();
    var expected = $"{context.Request.Scheme}://{context.Request.Host}";
    if (!string.IsNullOrEmpty(origin) && !origin.Equals(expected, StringComparison.OrdinalIgnoreCase)) { context.Response.StatusCode = 403; return; }
    if (!await controllerGate.WaitAsync(0)) { context.Response.StatusCode = 409; return; }
    WebSocket? socket = null;
    LiveScreenController? controller = null;
    try
    {
        socket = await context.WebSockets.AcceptWebSocketAsync();
        controller = live.Connect(device);
        var buffer = new byte[4096]; var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "session", id = controller.Id }, options),
            WebSocketMessageType.Text, true, context.RequestAborted);
        var rateWindow = DateTimeOffset.UtcNow; var messageCount = 0;
        while (socket.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
        {
            using var data = new MemoryStream(); WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), context.RequestAborted);
                if (result.MessageType == WebSocketMessageType.Close) { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None); return; }
                if (data.Length + result.Count > 8192) { await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message too large", CancellationToken.None); return; }
                await data.WriteAsync(buffer.AsMemory(0, result.Count), context.RequestAborted);
            } while (!result.EndOfMessage);
            if (result.MessageType != WebSocketMessageType.Text) continue;
            var now = DateTimeOffset.UtcNow; if (now - rateWindow >= TimeSpan.FromSeconds(1)) { rateWindow = now; messageCount = 0; }
            if (++messageCount > 300) { await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Too many commands", CancellationToken.None); return; }
            if (!pairing.HasDevice(device.Id)) { await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Device revoked", context.RequestAborted); return; }
            try
            {
                var message = JsonSerializer.Deserialize<ControlMessage>(data.ToArray(), options);
                if (message is not null && state.Enabled)
                {
                    if (message.Type != "screenPointer") input.Execute(message);
                    else if (live.GetPointerBounds(controller, message.Display, message.Generation) is { } bounds)
                        input.Execute(message, bounds);
                }
            }
            catch (JsonException) { }
            catch (Exception error) { app.Logger.LogWarning(error, "Remote-control command failed."); }
        }
    }
    catch (Exception error) when (error is WebSocketException or OperationCanceledException) { }
    finally
    {
        if (controller is not null) live.Disconnect(controller);
        try { input.ReleaseButtons(); }
        catch (Exception error) { app.Logger.LogWarning(error, "Held mouse buttons could not be released cleanly."); }
        socket?.Dispose();
        controllerGate.Release();
    }
});

var pairingService = app.Services.GetRequiredService<PairingService>();
app.StartAsync().GetAwaiter().GetResult();
// Native file pickers require an STA thread; keep the tray on its own UI thread.
var trayThread = new Thread(() =>
{
    using var tray = new RemoteDeckTrayContext(app, pairingService, app.Services.GetRequiredService<RemoteDeckState>(),
        app.Services.GetRequiredService<FileTransferService>(), app.Services.GetRequiredService<LiveScreenService>());
    Application.Run(tray);
});
trayThread.SetApartmentState(ApartmentState.STA);
trayThread.Start();
trayThread.Join();
using (var shutdownTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
{
    try { app.StopAsync(shutdownTimeout.Token).GetAwaiter().GetResult(); }
    catch (OperationCanceledException) { }
}
mutex.ReleaseMutex(); mutex.Dispose();

public sealed record PairRequest(string? Code, string? DeviceName);

public sealed class RemoteDeckTrayContext : ApplicationContext
{
    private readonly WebApplication _app; private readonly PairingService _pairing; private readonly RemoteDeckState _state; private readonly NotifyIcon _icon;
    private readonly FileTransferService _transfers;
    private readonly LiveScreenService _live;
    private readonly System.Windows.Forms.Timer _sharingTimer;
    private string? _screenViewer;
    private CancellationTokenSource? _sharingCancellation;
    public RemoteDeckTrayContext(WebApplication app, PairingService pairing, RemoteDeckState state, FileTransferService transfers, LiveScreenService live)
    {
        _app = app; _pairing = pairing; _state = state; _transfers = transfers; _live = live;
        var applicationIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        _icon = new NotifyIcon { Icon = applicationIcon, Text = "RemoteDeck", Visible = true };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Show connection details", null, (_, _) => ShowDetails());
        menu.Items.Add("Regenerate pairing code", null, (_, _) => { _pairing.RegenerateCode(); ShowDetails(); });
        var devicesMenu = new ToolStripMenuItem("Revoke a paired device");
        menu.Items.Add(devicesMenu);
        var sendMenu = new ToolStripMenuItem("Send files to device");
        menu.Items.Add(sendMenu);
        menu.Items.Add("Open received files", null, (_, _) =>
            Process.Start(new ProcessStartInfo(_transfers.ReceivedDirectory) { UseShellExecute = true }));
        menu.Items.Add("Stop sharing all files", null, (_, _) =>
        {
            _sharingCancellation?.Cancel();
            _transfers.StopSharingAll();
            _icon.ShowBalloonTip(3000, "RemoteDeck", "Shared files have been removed. Your original files are unchanged.", ToolTipIcon.Info);
        });
        var fileTransfersItem = new ToolStripMenuItem("Enable file transfers") { Checked = state.FileTransfersEnabled, CheckOnClick = true };
        fileTransfersItem.CheckedChanged += (_, _) => _state.FileTransfersEnabled = fileTransfersItem.Checked;
        menu.Items.Add(fileTransfersItem);
        menu.Items.Add(new ToolStripSeparator());
        var stopScreen = new ToolStripMenuItem("Stop Live Screen", null, (_, _) => _live.Stop()) { Enabled = false };
        menu.Items.Add(stopScreen);
        menu.Opening += (_, _) =>
        {
            stopScreen.Enabled = _live.SharingWith is not null;
            devicesMenu.DropDownItems.Clear();
            sendMenu.DropDownItems.Clear();
            sendMenu.Enabled = _state.FileTransfersEnabled && _sharingCancellation is null;
            var devices = _pairing.GetDevices();
            if (devices.Count == 0) devicesMenu.DropDownItems.Add("No paired devices");
            if (devices.Count == 0) sendMenu.DropDownItems.Add(new ToolStripMenuItem("Pair a device first") { Enabled = false });
            foreach (var device in devices)
            {
                var item = new ToolStripMenuItem($"{device.Name} ({device.CreatedUtc.LocalDateTime:g})");
                item.Click += (_, _) => { _pairing.Revoke(device.Id); _live.Stop(device.Id); };
                devicesMenu.DropDownItems.Add(item);
                var sendItem = new ToolStripMenuItem($"{device.Name} ({device.CreatedUtc.LocalDateTime:g})");
                sendItem.Click += async (_, _) => await ShareFilesAsync(device);
                sendMenu.DropDownItems.Add(sendItem);
            }
        };
        menu.Items.Add("Enable remote control", null, (_, _) => { _state.Enabled = true; });
        menu.Items.Add("Disable remote control", null, (_, _) =>
        {
            _state.Enabled = false;
            _live.Stop();
            _app.Services.GetRequiredService<WindowsInputService>().ReleaseButtons();
        });
        menu.Items.Add("Revoke all paired devices", null, (_, _) => { _pairing.ForgetAll(); _live.Stop(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());
        _icon.ContextMenuStrip = menu;
        _icon.DoubleClick += (_, _) => ShowDetails();
        _sharingTimer = new System.Windows.Forms.Timer { Interval = 400 };
        _sharingTimer.Tick += (_, _) =>
        {
            var viewer = _live.SharingWith;
            if (viewer == _screenViewer) return;
            _screenViewer = viewer;
            _icon.Text = viewer is null ? "RemoteDeck" : "RemoteDeck — Live Screen is on";
            if (viewer is not null)
                _icon.ShowBalloonTip(3500, "RemoteDeck Live Screen", $"Sharing your screen with {viewer}. Use the tray menu to stop.", ToolTipIcon.Info);
        };
        _sharingTimer.Start();
    }
    private async Task ShareFilesAsync(PairedDevice device)
    {
        if (_sharingCancellation is not null) return;
        using var picker = new OpenFileDialog { Title = $"Send files to {device.Name}", Multiselect = true, CheckFileExists = true };
        if (picker.ShowDialog() != DialogResult.OK) return;
        using var cancellation = new CancellationTokenSource();
        _sharingCancellation = cancellation;
        var prepared = 0;
        try
        {
            foreach (var path in picker.FileNames)
            {
                _icon.Text = $"RemoteDeck: preparing {prepared + 1} of {picker.FileNames.Length}";
                await _transfers.ShareAsync(path, device.Id, cancellation.Token);
                prepared++;
            }
            _icon.ShowBalloonTip(5000, "Files ready to download", $"{prepared} file(s) ready for {device.Name}. Open Files in RemoteDeck on that device.", ToolTipIcon.Info);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TransferException)
        {
            _app.Logger.LogWarning(error, "Could not prepare files for sharing.");
            MessageBox.Show($"{prepared} file(s) prepared.\n\n{error.Message}", "RemoteDeck file transfer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _sharingCancellation = null;
            if (_icon.Visible) _icon.Text = _screenViewer is null ? "RemoteDeck" : "RemoteDeck — Live Screen is on";
        }
    }
    private void ShowDetails()
    {
        var addresses = GetLocalIpv4Addresses().Select(a => $"http://{a}:8765");
        var devices = _pairing.GetDevices();
        MessageBox.Show($"RemoteDeck\n\nPairing code: {_pairing.CurrentPairingCode}\n\nOpen on your device:\n{string.Join("\n", addresses)}\n\nPaired devices: {devices.Count}\nRemote control: {(_state.Enabled ? "enabled" : "disabled")}\nFile transfers: {(_state.FileTransfersEnabled ? "enabled" : "disabled")}\n\nReceive files in:\n{_transfers.ReceivedDirectory}", "RemoteDeck", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
    private static IEnumerable<IPAddress> GetLocalIpv4Addresses() => Dns.GetHostEntry(Dns.GetHostName()).AddressList.Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
    protected override void Dispose(bool disposing)
    {
        if (disposing) { _sharingTimer.Dispose(); _icon.Visible = false; _icon.Dispose(); }
        base.Dispose(disposing);
    }
    protected override void ExitThreadCore()
    {
        // Leave the UI message loop first. Blocking it on Kestrel shutdown can
        // leave the process and notification icon present when a client was connected.
        _sharingCancellation?.Cancel();
        _live.Stop();
        _icon.Visible = false;
        base.ExitThreadCore();
    }
}
