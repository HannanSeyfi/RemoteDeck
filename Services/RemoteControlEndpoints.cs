using System.Net.WebSockets;
using System.Text.Json;

namespace RemoteDeck;

public static class RemoteControlEndpoints
{
    public static void MapRemoteControl(this WebApplication app)
    {
        var controllerGate = new SemaphoreSlim(1, 1);
        app.MapPost("/api/socket-ticket", (SocketTicketRequest request, HttpContext context, PairingService pairing,
            RemoteDeckState state, LiveScreenService live, SocketTickets tickets) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (context.Request.Headers["X-RemoteDeck-Request"] != "1" ||
                context.Request.Headers["Sec-Fetch-Site"] == "cross-site" || !HasExpectedOrigin(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var device = pairing.GetDevice(context.Request.Cookies["rd_token"]);
            if (device is null) return Results.Unauthorized();
            if (!state.Enabled) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            Guid? replacesController = null;
            if (request.Session is { } session)
            {
                if (!live.OwnsController(device.Id, session)) return Results.Conflict();
            }
            else if (controllerGate.CurrentCount == 0)
            {
                replacesController = request.TakeControl ? live.ControllerId : null;
                if (replacesController is null) return Results.Conflict();
            }

            var protocol = tickets.Issue(device, request.Session, replacesController);
            return protocol is null ? Results.StatusCode(StatusCodes.Status429TooManyRequests) : Results.Ok(new { protocol });
        });

        app.MapGet("/ws/live-screen", (HttpContext context, LiveScreenService live) => live.HandleAsync(context));
        app.MapGet("/ws/live-audio", (HttpContext context, LiveScreenService live) => live.HandleAsync(context, audio: true));
        app.MapGet("/ws", async (HttpContext context, PairingService pairing, WindowsInputService input,
            RemoteDeckState state, LiveScreenService live, SocketTickets tickets) =>
        {
            if (!state.Enabled) { context.Response.StatusCode = 503; return; }
            if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
            if (!HasExpectedOrigin(context)) { context.Response.StatusCode = 403; return; }
            var authorization = tickets.Authorize(context, session: null);
            if (authorization is null) { context.Response.StatusCode = 401; return; }

            var cancellation = context.RequestAborted;
            var admitted = await controllerGate.WaitAsync(0, cancellation);
            if (!admitted && authorization.ReplacesController is { } previous && live.AbortController(previous))
                admitted = await controllerGate.WaitAsync(TimeSpan.FromSeconds(3), cancellation);
            if (!admitted) { context.Response.StatusCode = 409; return; }

            LiveScreenController? controller = null;
            try
            {
                var device = authorization.Device;
                if (!state.Enabled || !pairing.HasDevice(device.Id))
                {
                    context.Response.StatusCode = state.Enabled ? 401 : 503;
                    return;
                }
                using var socket = await context.WebSockets.AcceptWebSocketAsync(authorization.Protocol);
                controller = live.Connect(device, context.Abort);
                var buffer = new byte[4096];
                var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "session", id = controller.Id }, options),
                    WebSocketMessageType.Text, true, cancellation);
                var rateWindow = DateTimeOffset.UtcNow;
                var messageCount = 0;
                while (socket.State == WebSocketState.Open && !cancellation.IsCancellationRequested)
                {
                    using var data = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellation);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", cancellation);
                            return;
                        }
                        if (data.Length + result.Count > 8192)
                        {
                            await socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "Message too large", cancellation);
                            return;
                        }
                        await data.WriteAsync(buffer.AsMemory(0, result.Count), cancellation);
                    } while (!result.EndOfMessage);
                    if (result.MessageType != WebSocketMessageType.Text) continue;
                    var now = DateTimeOffset.UtcNow;
                    if (now - rateWindow >= TimeSpan.FromSeconds(1)) { rateWindow = now; messageCount = 0; }
                    if (++messageCount > 300 || !pairing.HasDevice(device.Id))
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Control unavailable", cancellation);
                        return;
                    }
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
                controllerGate.Release();
            }
        });
    }

    private static bool HasExpectedOrigin(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();
        var expected = $"{context.Request.Scheme}://{context.Request.Host}";
        return string.IsNullOrEmpty(origin) || origin.Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    public sealed record SocketTicketRequest(Guid? Session = null, bool TakeControl = false);
}
