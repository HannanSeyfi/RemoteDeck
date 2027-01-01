using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Connections;

namespace RemoteDeck;

public sealed class LiveScreenService(PairingService pairing, RemoteDeckState state, SocketTickets tickets, ILogger<LiveScreenService> logger)
{
    private readonly object _gate = new();
    private LiveScreenController? _controller;
    private Action? _abortController;
    private CancellationTokenSource? _stream;
    private CancellationTokenSource? _audio;
    private ScreenPointerTarget? _pointerTarget;

    public string? SharingWith
    {
        get { lock (_gate) return _stream is { IsCancellationRequested: false } ? _controller?.Device.Name : null; }
    }

    public Guid? ControllerId
    {
        get { lock (_gate) return _controller?.Id; }
    }

    public bool OwnsController(string deviceId, Guid session)
    {
        lock (_gate) return _controller?.Id == session && _controller.Device.Id == deviceId;
    }

    public LiveScreenController Connect(PairedDevice device, Action abortController)
    {
        lock (_gate)
        {
            _abortController = abortController;
            return _controller = new LiveScreenController(Guid.NewGuid(), device);
        }
    }

    public bool AbortController(Guid expectedId)
    {
        lock (_gate)
        {
            if (_controller?.Id != expectedId || _abortController is null) return false;
            _abortController();
            return true;
        }
    }

    public void Disconnect(LiveScreenController controller)
    {
        lock (_gate)
        {
            if (_controller != controller) return;
            _stream?.Cancel();
            _controller = null;
            _abortController = null;
        }
    }

    public Rectangle? GetPointerBounds(LiveScreenController controller, string? display, int generation)
    {
        lock (_gate)
        {
            if (_controller != controller || _stream is not { IsCancellationRequested: false } || _pointerTarget is not { } target)
                return null;
            if (display is not null && (display != target.Display.Id || generation != target.Generation))
                return null;
            return target.Display.Bounds;
        }
    }

    public void Stop(string? deviceId = null)
    {
        lock (_gate)
        {
            if (deviceId is null || _controller?.Device.Id == deviceId) _stream?.Cancel();
        }
    }

    public async Task HandleAsync(HttpContext context, bool audio = false)
    {
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
        var expected = $"{context.Request.Scheme}://{context.Request.Host}";
        if (!expected.Equals(context.Request.Headers.Origin.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = 403;
            return;
        }

        if (!state.Enabled) { context.Response.StatusCode = 503; return; }
        if (!Guid.TryParse(context.Request.Query["session"], out var id)) { context.Response.StatusCode = 400; return; }
        var authorization = tickets.Authorize(context, id);
        if (authorization is null) { context.Response.StatusCode = 401; return; }
        var device = authorization.Device;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        CancellationTokenRegistration streamRegistration = default;
        lock (_gate)
        {
            if (_controller?.Id != id || _controller.Device.Id != device.Id)
            {
                context.Response.StatusCode = 409;
                return;
            }
            if (audio)
            {
                if (_stream is not { IsCancellationRequested: false } || _pointerTarget is null)
                {
                    context.Response.StatusCode = 409;
                    return;
                }
                _audio?.Cancel();
                _audio = cancellation;
                streamRegistration = _stream.Token.Register(cancellation.Cancel);
            }
            else
            {
                _stream?.Cancel();
                _stream = cancellation;
                _pointerTarget = null;
            }
        }

        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync(authorization.Protocol);
            if (audio)
            {
                try
                {
                    await LiveAudio.StreamAsync(socket, cancellation);
                }
                catch (Exception error) when (error is ExternalException or InvalidOperationException or NotSupportedException)
                {
                    logger.LogDebug(error, "Windows playback capture failed.");
                }
            }
            else await StreamAsync(socket, device.Id, cancellation);
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException or ConnectionAbortedException)
        {
            // Switching back to the trackpad closes the viewer socket.
        }
        catch (ExternalException error)
        {
            logger.LogDebug(error, "The Windows desktop could not be captured.");
        }
        finally
        {
            lock (_gate)
            {
                streamRegistration.Unregister();
                if (_audio == cancellation) _audio = null;
                if (_stream == cancellation)
                {
                    _audio?.Cancel();
                    _stream = null;
                    _pointerTarget = null;
                }
            }
        }
    }

    private async Task StreamAsync(WebSocket socket, string deviceId, CancellationTokenSource cancellation)
    {
        var client = new LiveScreenClient();
        var receiver = client.ReceiveAsync(socket, cancellation);
        var token = cancellation.Token;
        using var encoder = new ScreenFrameEncoder();
        var profile = 1;
        var slow = false;
        var delayAverage = 0d;
        var lastProfileChange = Stopwatch.GetTimestamp();
        var lastFrame = Stopwatch.GetTimestamp();
        var lastMotion = lastFrame;
        var lastActivity = lastFrame;
        var sequence = 0;
        var desktopUnavailable = false;
        var displays = Array.Empty<LiveDisplay>();
        var lastDisplayCheck = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
        var selection = -1;
        var generation = 0;
        LiveDisplay? currentDisplay = null;
        try
        {
            while (!token.IsCancellationRequested && state.Enabled && pairing.HasDevice(deviceId))
            {
                var started = Stopwatch.GetTimestamp();
                var settings = client.Settings;
                var displaysChanged = false;
                if (Stopwatch.GetElapsedTime(lastDisplayCheck).TotalSeconds >= 1)
                {
                    var available = GetDisplays();
                    displaysChanged = !available.SequenceEqual(displays);
                    displays = available;
                    lastDisplayCheck = started;
                }
                var display = displays.FirstOrDefault(candidate => candidate.Id == settings.Display) ?? displays.FirstOrDefault();
                if (currentDisplay != display || selection != settings.Selection)
                {
                    selection = settings.Selection;
                    generation++;
                    currentDisplay = display;
                    encoder.Reset();
                    SetPointerTarget(cancellation, null);
                    displaysChanged = true;
                }
                if (displaysChanged)
                {
                    var payload = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        type = "displays", selection, generation,
                        active = currentDisplay?.Id,
                        displays = displays.Select(item => new { id = item.Id, label = item.Label })
                    });
                    await socket.SendAsync(payload, WebSocketMessageType.Text, true, token);
                }
                if (display is null)
                {
                    await Task.Delay(500, token);
                    continue;
                }
                var moving = Stopwatch.GetElapsedTime(lastMotion).TotalMilliseconds < 400;
                var height = settings.Quality switch
                {
                    "720p" => 720,
                    "1080p" => 1080,
                    _ => profile switch { 0 => 540, 2 => 1080, _ => 720 }
                };
                var quality = moving ? (slow ? 63L : 78L) : 88L;
                ScreenFrame? frame = null;
                try
                {
                    frame = encoder.Capture(sequence + 1, display.Bounds, height, quality, settings.Region,
                        Stopwatch.GetElapsedTime(lastFrame).TotalMilliseconds >= 350);
                    desktopUnavailable = false;
                }
                catch (ExternalException)
                {
                    encoder.Reset();
                    SetPointerTarget(cancellation, null);
                    if (!desktopUnavailable)
                    {
                        await socket.SendAsync("paused"u8.ToArray(), WebSocketMessageType.Text, true, token);
                        desktopUnavailable = true;
                    }
                    await Task.Delay(500, token);
                    continue;
                }
                if (frame is not null && !token.IsCancellationRequested && state.Enabled && pairing.HasDevice(deviceId))
                {
                    sequence++;
                    SetPointerTarget(cancellation, new ScreenPointerTarget(display, generation));
                    if (frame.Motion) lastMotion = started;
                    if (frame.HasActivity) lastActivity = started;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(4));
                    var sent = Stopwatch.GetTimestamp();
                    await socket.SendAsync(frame.Bytes, WebSocketMessageType.Binary, true, deadline.Token);
                    await client.WaitForFrameAsync(sequence, deadline.Token);
                    lastFrame = Stopwatch.GetTimestamp();
                    var delay = Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
                    delayAverage = delayAverage == 0 ? delay : delayAverage * .82 + delay * .18;
                    slow = delayAverage > 95 || (slow && delayAverage > 60);

                    if (settings.Quality == "auto")
                    {
                        var sinceChange = Stopwatch.GetElapsedTime(lastProfileChange).TotalSeconds;
                        if (slow && (frame.Motion || moving || delayAverage > 175) && profile > 0 && sinceChange > 1.5)
                        {
                            profile--;
                            lastProfileChange = lastFrame;
                        }
                        else if (!slow && delayAverage < 45 && profile < 2 && sinceChange > 3)
                        {
                            profile++;
                            lastProfileChange = lastFrame;
                        }
                    }
                }
                // Idle capture checks for changes at 15 fps. The selected limit
                // applies during activity and never bypasses backpressure.
                var active = Stopwatch.GetElapsedTime(lastActivity).TotalMilliseconds < 400;
                var rate = settings.FrameRate is { } limit
                    ? active ? limit : Math.Min(limit, 15)
                    : moving || frame?.Motion == true ? 30 : 15;
                if (slow) rate = Math.Min(rate, 10);
                var remaining = Math.Ceiling(1000d / rate - Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                if (remaining > 0) await Task.Delay(TimeSpan.FromMilliseconds(remaining), token);
            }
        }
        finally
        {
            cancellation.Cancel();
            await receiver;
        }
    }

    private void SetPointerTarget(CancellationTokenSource stream, ScreenPointerTarget? target)
    {
        lock (_gate)
        {
            if (_stream != stream) return;
            _pointerTarget = target;
            if (target is null) _audio?.Cancel();
        }
    }

    private static LiveDisplay[] GetDisplays() => Screen.AllScreens
        .OrderByDescending(screen => screen.Primary)
        .ThenBy(screen => screen.DeviceName, StringComparer.OrdinalIgnoreCase)
        .Select(screen =>
        {
            var name = screen.DeviceName[(screen.DeviceName.LastIndexOf('\\') + 1)..];
            var label = name.StartsWith("DISPLAY", StringComparison.OrdinalIgnoreCase) ? $"Display {name[7..]}" : name;
            if (screen.Primary) label += " (Primary)";
            return new LiveDisplay(screen.DeviceName, label, screen.Bounds);
        }).ToArray();

    private sealed record LiveDisplay(string Id, string Label, Rectangle Bounds);
    private sealed record ScreenPointerTarget(LiveDisplay Display, int Generation);
}

public sealed record LiveScreenController(Guid Id, PairedDevice Device);

internal sealed record ScreenRegion(double X, double Y, double Width, double Height);

internal sealed record ScreenSettings(
    string Quality = "auto", ScreenRegion? Region = null, string? Display = null, int Selection = 0, int? FrameRate = null);

internal sealed class LiveScreenClient
{
    private readonly Channel<int> _acknowledgements = Channel.CreateBounded<int>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropOldest
    });
    public volatile ScreenSettings Settings = new();

    public async Task WaitForFrameAsync(int sequence, CancellationToken cancellation)
    {
        while (await _acknowledgements.Reader.ReadAsync(cancellation) != sequence) { }
    }

    public async Task ReceiveAsync(WebSocket socket, CancellationTokenSource cancellation)
    {
        var buffer = new byte[2048];
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var count = 0;
                WebSocketReceiveResult message;
                do
                {
                    if (count == buffer.Length) return;
                    message = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, count, buffer.Length - count), cancellation.Token);
                    if (message.MessageType != WebSocketMessageType.Text) return;
                    count += message.Count;
                } while (!message.EndOfMessage);
                try
                {
                    using var json = JsonDocument.Parse(buffer.AsMemory(0, count));
                    var root = json.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    if (root.TryGetProperty("ack", out var ack) && ack.ValueKind == JsonValueKind.Number && ack.TryGetInt32(out var sequence))
                        _acknowledgements.Writer.TryWrite(sequence);
                    if (root.TryGetProperty("quality", out var mode) && mode.ValueKind == JsonValueKind.String)
                    {
                        var quality = mode.GetString();
                        if (quality is "auto" or "720p" or "1080p")
                        {
                            var display = root.TryGetProperty("display", out var id) && id.ValueKind == JsonValueKind.String
                                ? id.GetString() : null;
                            var selection = root.TryGetProperty("selection", out var revision) && revision.ValueKind == JsonValueKind.Number
                                && revision.TryGetInt32(out var value) ? value : 0;
                            int? frameRate = root.TryGetProperty("fps", out var fps) && fps.ValueKind == JsonValueKind.Number
                                && fps.TryGetInt32(out var target) && target is 15 or 30 or 60 ? target : null;
                            Settings = new ScreenSettings(quality, ParseRegion(root), display, selection, frameRate);
                        }
                    }
                }
                catch (JsonException) { }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException or ConnectionAbortedException) { }
        finally { cancellation.Cancel(); }
    }

    private static ScreenRegion? ParseRegion(JsonElement root)
    {
        if (!root.TryGetProperty("region", out var region) || region.ValueKind != JsonValueKind.Array || region.GetArrayLength() != 4)
            return null;
        var values = new double[4];
        for (var i = 0; i < values.Length; i++)
        {
            var value = region[i];
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out values[i]) || !double.IsFinite(values[i]))
                return null;
        }
        var x = Math.Clamp(values[0], 0, .96);
        var y = Math.Clamp(values[1], 0, .96);
        return new ScreenRegion(x, y, Math.Clamp(values[2], .04, 1 - x), Math.Clamp(values[3], .04, 1 - y));
    }
}
