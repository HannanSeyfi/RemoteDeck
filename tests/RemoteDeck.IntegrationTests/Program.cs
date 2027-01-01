using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteDeck;
using NAudio.Wave;

var serve = args.Contains("--serve");
var root = new DirectoryInfo(AppContext.BaseDirectory);
while (root is not null && !File.Exists(Path.Combine(root.FullName, "RemoteDeck.csproj"))) root = root.Parent;
if (root is null) throw new InvalidOperationException("Run the tests from the repository.");
var testDirectory = Path.Combine(root.FullName, "artifacts", "tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(testDirectory);
var options = new FileTransferOptions
{
    ReceivedDirectory = Path.Combine(testDirectory, "Received"),
    OutgoingDirectory = Path.Combine(testDirectory, "Outgoing")
};
var pairing = new PairingService(Path.Combine(testDirectory, "Pairing"));
pairing.TryPair(pairing.CurrentPairingCode, "Test phone", out var phoneToken);
pairing.TryPair(pairing.CurrentPairingCode, "Test tablet", out var tabletToken);
var phone = pairing.GetDevice(phoneToken)!;
var tablet = pairing.GetDevice(tabletToken)!;
var state = new RemoteDeckState();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root.FullName, WebRootPath = Path.Combine(root.FullName, "wwwroot") });
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(server => { server.Listen(IPAddress.Loopback, serve ? 18765 : 0); server.Limits.MaxRequestBodySize = 16 * 1024; });
builder.Services.AddSingleton(pairing);
builder.Services.AddSingleton(state);
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<FileTransferService>();
builder.Services.AddHostedService(services => services.GetRequiredService<FileTransferService>());
if (!serve)
{
    builder.Services.AddSingleton<SocketTickets>();
    builder.Services.AddSingleton<LiveScreenService>();
    builder.Services.AddSingleton<WindowsInputService>();
}
await using var app = builder.Build();
app.Use(async (context, next) =>
{
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self' ws: wss:; img-src 'self' data:; frame-ancestors 'none'";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    await next();
});
app.UseDefaultFiles(); app.UseStaticFiles();
if (!serve)
{
    app.UseWebSockets();
    app.MapRemoteControl();
}
app.MapFileTransfers();
app.MapGet("/api/status", (HttpContext context) => Results.Ok(new { paired = pairing.IsValid(context.Request.Cookies["rd_token"]), computerName = "RemoteDeck test laptop", enabled = true, fileTransfersEnabled = state.FileTransfersEnabled }));
// This test server never injects input or touches the user's pairing data.
app.MapPost("/api/pair", (TestPairRequest request, HttpContext context) =>
{
    if (!pairing.TryPair(request.Code ?? "", request.DeviceName ?? "", out var token)) return Results.Unauthorized();
    context.Response.Cookies.Append("rd_token", token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/" });
    return Results.Ok(new { paired = true });
});
await app.StartAsync();
var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
using var client = new HttpClient { BaseAddress = new Uri(address) };
client.DefaultRequestHeaders.Add("Cookie", $"rd_token={phoneToken}");
client.DefaultRequestHeaders.Add("X-RemoteDeck-Request", "1");
using var otherClient = new HttpClient { BaseAddress = new Uri(address) };
otherClient.DefaultRequestHeaders.Add("Cookie", $"rd_token={tabletToken}");
otherClient.DefaultRequestHeaders.Add("X-RemoteDeck-Request", "1");
var transfers = app.Services.GetRequiredService<FileTransferService>();
var passed = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new Exception($"FAIL: {description}");
    Console.WriteLine($"PASS: {description}"); passed++;
}
async Task<HttpResponseMessage> Upload(string name, byte[] bytes, HttpClient? sender = null)
{
    using var content = new ByteArrayContent(bytes);
    content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
    return await (sender ?? client).PostAsync($"/api/files/upload?name={Uri.EscapeDataString(name)}", content);
}
async Task ExpectTransferError(Func<Task> action, int status, string description)
{
    try { await action(); throw new Exception($"FAIL: {description}"); }
    catch (TransferException error) { Check(error.StatusCode == status, description); }
}

async Task VerifyControlConnections()
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    var cancellation = timeout.Token;
    var control = new UriBuilder(address) { Scheme = "ws", Path = "/ws" }.Uri;

    async Task<string> GetTicket(HttpClient sender, Guid? session = null, bool takeControl = false)
    {
        using var response = await sender.PostAsJsonAsync("/api/socket-ticket", new { session, takeControl }, cancellation);
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
        return body.RootElement.GetProperty("protocol").GetString()!;
    }

    ClientWebSocket OpenClient(string? protocol, string? origin = null)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Origin", origin ?? address);
        if (protocol is not null) socket.Options.AddSubProtocol(protocol);
        return socket;
    }

    async Task CheckRejected(string? protocol, HttpStatusCode status, string description, string? origin = null, Uri? endpoint = null)
    {
        using var socket = OpenClient(protocol, origin);
        try
        {
            await socket.ConnectAsync(endpoint ?? control, cancellation);
            Check(false, description);
        }
        catch (WebSocketException) { Check(socket.HttpStatusCode == status, description); }
    }

    async Task<Guid> ReadSession(ClientWebSocket socket)
    {
        var buffer = new byte[256];
        var result = await socket.ReceiveAsync(buffer.AsMemory(), cancellation);
        using var data = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
        return data.RootElement.GetProperty("id").GetGuid();
    }

    using var unpaired = new HttpClient { BaseAddress = client.BaseAddress };
    unpaired.DefaultRequestHeaders.Add("X-RemoteDeck-Request", "1");
    using var unauthorized = await unpaired.PostAsJsonAsync("/api/socket-ticket", new { }, cancellation);
    Check(unauthorized.StatusCode == HttpStatusCode.Unauthorized, "An unpaired device cannot obtain a WebSocket ticket");
    await CheckRejected(null, HttpStatusCode.Unauthorized, "A cookie-free WebSocket needs a ticket");

    var ticket = await GetTicket(client);
    await CheckRejected(ticket, HttpStatusCode.Forbidden, "A ticket cannot be used from a different browser origin", "https://untrusted.example");
    using var first = OpenClient(ticket);
    await first.ConnectAsync(control, cancellation);
    var firstSession = await ReadSession(first);
    Check(first.SubProtocol == ticket, "A paired device can connect when Safari omits the WebSocket cookie");
    await CheckRejected(ticket, HttpStatusCode.Unauthorized, "A WebSocket ticket can be used only once");

    using var busy = await otherClient.PostAsJsonAsync("/api/socket-ticket", new { }, cancellation);
    Check(busy.StatusCode == HttpStatusCode.Conflict, "Another paired device sees that the controller is occupied");
    using var wrongOwner = await otherClient.PostAsJsonAsync("/api/socket-ticket", new { session = firstSession }, cancellation);
    Check(wrongOwner.StatusCode == HttpStatusCode.Conflict, "A device cannot obtain a Live Screen ticket for another controller");
    var audio = new Uri(control, "/ws/live-audio?session=" + firstSession);
    await CheckRejected(null, HttpStatusCode.Unauthorized, "Listening requires pairing", endpoint: audio);
    await CheckRejected(await GetTicket(client, firstSession), HttpStatusCode.Conflict,
        "A controller cannot listen without an active screen stream", endpoint: audio);
    if (args.Contains("--audio"))
    {
        using var screen = OpenClient(await GetTicket(client, firstSession));
        await screen.ConnectAsync(new Uri(control, "/ws/live-screen?session=" + firstSession), cancellation);
        var buffer = new byte[65536];
        WebSocketReceiveResult frame;
        do
        {
            frame = await screen.ReceiveAsync(new ArraySegment<byte>(buffer), cancellation);
        } while (frame.MessageType != WebSocketMessageType.Binary);
        using var listener = OpenClient(await GetTicket(client, firstSession));
        await listener.ConnectAsync(audio, cancellation);
        var header = await listener.ReceiveAsync(buffer.AsMemory(), cancellation);
        using var format = JsonDocument.Parse(buffer.AsSpan(0, header.Count).ToArray());
        Check(format.RootElement.GetProperty("rate").GetInt32() > 0 &&
              format.RootElement.GetProperty("channels").GetInt32() > 0, "Loopback reports the playback format");
        // Loopback only emits packets while the output device is playing.
        using var output = new WasapiOut();
        output.Init(new SilenceProvider(new WaveFormat(48000, 16, 2)));
        output.Play();
        var packet = await listener.ReceiveAsync(buffer.AsMemory(), cancellation);
        Check(packet.MessageType == WebSocketMessageType.Binary && packet.Count > 0 &&
              packet.Count % (2 * format.RootElement.GetProperty("channels").GetInt32()) == 0,
              "Windows playback reaches the paired viewer as complete PCM frames");
        await listener.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cancellation);
    }
    var liveTicket = await GetTicket(client, firstSession);
    await CheckRejected(liveTicket, HttpStatusCode.Unauthorized, "A Live Screen ticket cannot be used for remote input");

    using var second = OpenClient(await GetTicket(otherClient, takeControl: true));
    await second.ConnectAsync(control, cancellation);
    var secondSession = await ReadSession(second);
    Check(secondSession != firstSession, "Taking control opens a new controller without the WebSocket cookie");
    using var retired = await client.PostAsJsonAsync("/api/socket-ticket", new { session = firstSession }, cancellation);
    Check(retired.StatusCode == HttpStatusCode.Conflict, "The previous controller can no longer request Live Screen");
    await second.CloseAsync(WebSocketCloseStatus.NormalClosure, "", cancellation);
}

if (serve)
{
    var source = Path.Combine(testDirectory, "Laptop notes.txt");
    await File.WriteAllTextAsync(source, "A file shared from the laptop.\n");
    var uiDeviceId = "";
    // The browser pairs normally. Seed its inbox once it has paired.
    _ = Task.Run(async () =>
    {
        while (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
        {
            var device = pairing.GetDevices().FirstOrDefault(d => d.Id != phone.Id && d.Id != tablet.Id);
            if (device is not null && device.Id != uiDeviceId)
            {
                await transfers.ShareAsync(source, device.Id);
                uiDeviceId = device.Id;
            }
            await Task.Delay(500);
        }
    });
    Console.WriteLine($"UI test server: {address}\nPairing code: {pairing.CurrentPairingCode}\nTest directory: {testDirectory}");
    await app.WaitForShutdownAsync();
    return;
}

try
{
    await VerifyControlConnections();
    using var anonymous = new HttpClient { BaseAddress = client.BaseAddress };
    Check((await anonymous.GetAsync("/api/files")).StatusCode == HttpStatusCode.Unauthorized, "Unpaired clients cannot list files");
    Check((await Upload("blocked.txt", [1], anonymous)).StatusCode == HttpStatusCode.Unauthorized, "Unpaired clients cannot upload");
    using (var missingHeader = new HttpRequestMessage(HttpMethod.Delete, "/api/files/unknown"))
    {
        missingHeader.Headers.Add("Cookie", $"rd_token={phoneToken}");
        Check((await anonymous.SendAsync(missingHeader)).StatusCode == HttpStatusCode.Forbidden, "Mutations require the same-origin custom header");
    }
    using (var crossOrigin = new HttpRequestMessage(HttpMethod.Get, "/api/files"))
    {
        crossOrigin.Headers.Add("Origin", "https://untrusted.example");
        Check((await client.SendAsync(crossOrigin)).StatusCode == HttpStatusCode.Forbidden, "Cross-origin requests are rejected");
    }
    using (var crossSite = new HttpRequestMessage(HttpMethod.Get, "/api/files"))
    {
        crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
        Check((await client.SendAsync(crossSite)).StatusCode == HttpStatusCode.Forbidden, "Cross-site navigation cannot retrieve files");
    }
    var bytes = RandomNumberGenerator.GetBytes(8 * 1024 * 1024 + 31);
    using (var response = await Upload("photo & notes.bin", bytes))
    {
        Check(response.IsSuccessStatusCode, "Uploads larger than the control API's 16 KB limit succeed");
        var received = (await response.Content.ReadFromJsonAsync<ReceivedFile>())!;
        Check(received.Size == bytes.Length && (await File.ReadAllBytesAsync(Path.Combine(options.ReceivedDirectory, received.Name))).SequenceEqual(bytes), "Uploaded bytes are preserved exactly");
    }
    var duplicates = await Task.WhenAll(Upload("photo & notes.bin", bytes), Upload("photo & notes.bin", bytes));
    Check(duplicates.All(r => r.IsSuccessStatusCode) && File.Exists(Path.Combine(options.ReceivedDirectory, "photo & notes (1).bin")) && File.Exists(Path.Combine(options.ReceivedDirectory, "photo & notes (2).bin")), "Concurrent duplicate names never overwrite existing files");
    foreach (var response in duplicates) response.Dispose();
    Check((await Upload("empty.txt", [])).IsSuccessStatusCode && new FileInfo(Path.Combine(options.ReceivedDirectory, "empty.txt")).Length == 0, "Empty files transfer correctly");
    Check((await Upload("یادداشت فارسی.txt", [1, 2, 3])).IsSuccessStatusCode, "Unicode and Persian filenames are supported");
    foreach (var name in new[] { "../escape.txt", "..\\escape.txt", "C:\\escape.txt", "file.txt:payload", "CON.txt", "LPT1", "COM¹.txt", "trailing.", " space.txt", "a\nb.txt" })
        Check((await Upload(name, [1])).StatusCode == HttpStatusCode.BadRequest, $"Unsafe filename rejected: {JsonSerializer.Serialize(name)}");
    using (var wrongType = new StringContent("not a file"))
        Check((await client.PostAsync("/api/files/upload?name=bad.txt", wrongType)).StatusCode == HttpStatusCode.UnsupportedMediaType, "Unexpected upload content types are rejected");
    await ExpectTransferError(() => transfers.ReceiveAsync(Stream.Null, "oversize.bin", FileTransferOptions.MaxFileBytes + 1, phone.Id, CancellationToken.None), 413, "Files above 10 GB are rejected before writing");
    await ExpectTransferError(() => transfers.ReceiveAsync(new MemoryStream([1]), "short.bin", 2, phone.Id, CancellationToken.None), 400, "Short bodies are discarded");
    await ExpectTransferError(() => transfers.ReceiveAsync(new MemoryStream([1, 2]), "long.bin", 1, phone.Id, CancellationToken.None), 400, "Bodies longer than the declared size are discarded");
    using (var canceled = new CancellationTokenSource())
    {
        canceled.Cancel();
        try { await transfers.ReceiveAsync(new MemoryStream(bytes), "canceled.bin", bytes.Length, phone.Id, canceled.Token); throw new Exception("Cancellation was ignored"); }
        catch (OperationCanceledException) { Check(!File.Exists(Path.Combine(options.ReceivedDirectory, "canceled.bin")), "Canceled files are never committed"); }
    }
    // Cancel a real TCP upload midway through its body.
    using (var tcp = new TcpClient())
    {
        await tcp.ConnectAsync(client.BaseAddress!.Host, client.BaseAddress.Port);
        var header = $"POST /api/files/upload?name=aborted.bin HTTP/1.1\r\nHost: {client.BaseAddress.Authority}\r\nCookie: rd_token={phoneToken}\r\nX-RemoteDeck-Request: 1\r\nContent-Type: application/octet-stream\r\nContent-Length: 1048576\r\n\r\n";
        await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes(header));
        await tcp.GetStream().WriteAsync(new byte[4096]);
        await Task.Delay(100);
    }
    for (var attempt = 0; attempt < 30 && Directory.EnumerateFiles(Path.Combine(options.ReceivedDirectory, ".incoming")).Any(); attempt++) await Task.Delay(50);
    Check(!File.Exists(Path.Combine(options.ReceivedDirectory, "aborted.bin")) && !Directory.EnumerateFiles(Path.Combine(options.ReceivedDirectory, ".incoming")).Any(), "Disconnected uploads clean up partial files");
    using (var tcp = new TcpClient())
    {
        await tcp.ConnectAsync(client.BaseAddress!.Host, client.BaseAddress.Port);
        var header = $"POST /api/files/upload?name=oversize.bin HTTP/1.1\r\nHost: {client.BaseAddress.Authority}\r\nCookie: rd_token={phoneToken}\r\nX-RemoteDeck-Request: 1\r\nContent-Type: application/octet-stream\r\nContent-Length: {FileTransferOptions.MaxFileBytes + 1}\r\n\r\n";
        await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes(header));
        using var reader = new StreamReader(tcp.GetStream());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Check((await reader.ReadLineAsync(timeout.Token))?.Contains("413") == true, "Oversized HTTP uploads are rejected before receiving their contents");
    }
    using (var content = new StreamContent(new WaitingStream()))
    {
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        // Explicit chunked transfer omits Content-Length; the server rejects it before reading.
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/files/upload?name=unknown-size.bin") { Content = content };
        request.Headers.TransferEncodingChunked = true;
        request.Headers.ExpectContinue = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Check((await client.SendAsync(request, timeout.Token)).StatusCode == HttpStatusCode.LengthRequired, "Unknown-size HTTP uploads receive a clear size-required response");
    }
    using (var cancellation = new CancellationTokenSource())
    {
        var first = transfers.ReceiveAsync(new WaitingStream(), "waiting-1.bin", 1, phone.Id, cancellation.Token);
        var second = transfers.ReceiveAsync(new WaitingStream(), "waiting-2.bin", 1, phone.Id, cancellation.Token);
        await ExpectTransferError(() => transfers.ReceiveAsync(Stream.Null, "waiting-3.bin", 0, phone.Id, cancellation.Token), 429, "Concurrent uploads are bounded without queueing unbounded request bodies");
        cancellation.Cancel();
        try { await Task.WhenAll(first, second); } catch (OperationCanceledException) { }
        Check(!Directory.EnumerateFiles(Path.Combine(options.ReceivedDirectory, ".incoming")).Any(), "Mid-stream cancellation releases upload slots and deletes partials");
    }
    var sourcePath = Path.Combine(testDirectory, "Laptop source.bin");
    await File.WriteAllBytesAsync(sourcePath, bytes);
    var offer = await transfers.ShareAsync(sourcePath, phone.Id);
    await File.WriteAllTextAsync(sourcePath, "The original can change without altering the shared snapshot.");
    var listing = await client.GetStringAsync("/api/files");
    Check(listing.Contains(offer.Id) && !listing.Contains(testDirectory) && !listing.Contains(phone.Id), "The inbox lists only safe metadata and opaque download IDs");
    Check(!(await otherClient.GetStringAsync("/api/files")).Contains(offer.Id), "Other paired devices cannot see this device's inbox");
    Check((await otherClient.GetAsync($"/api/files/{offer.Id}/download")).StatusCode == HttpStatusCode.NotFound, "Other devices cannot download a known file ID");
    Check((await otherClient.DeleteAsync($"/api/files/{offer.Id}")).StatusCode == HttpStatusCode.NotFound, "Other devices cannot dismiss a known file ID");
    using (var download = await client.GetAsync($"/api/files/{offer.Id}/download"))
    {
        Check((await download.Content.ReadAsByteArrayAsync()).SequenceEqual(bytes), "Downloads preserve the selected snapshot exactly");
        Check(download.Content.Headers.ContentDisposition?.DispositionType == "attachment" && download.Content.Headers.ContentType?.MediaType == "application/octet-stream", "Downloads are attachments instead of executable web content");
    }
    using (var request = new HttpRequestMessage(HttpMethod.Get, $"/api/files/{offer.Id}/download"))
    {
        request.Headers.Range = new RangeHeaderValue(100, 199);
        using var response = await client.SendAsync(request);
        Check(response.StatusCode == HttpStatusCode.PartialContent && (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(bytes[100..200]), "Downloads support byte ranges for browser resume");
    }
    using (var request = new HttpRequestMessage(HttpMethod.Head, $"/api/files/{offer.Id}/download"))
    {
        using var response = await client.SendAsync(request);
        Check(response.IsSuccessStatusCode && response.Content.Headers.ContentLength == bytes.Length && (await response.Content.ReadAsByteArrayAsync()).Length == 0, "HEAD returns download metadata without a body");
    }
    using (var restored = new FileTransferService(options, pairing, state, NullLogger<FileTransferService>.Instance))
        Check(restored.GetSharedFiles(phone.Id).Single().Id == offer.Id, "Pending shares survive a laptop application restart");
    var restoredPairing = new PairingService(Path.Combine(testDirectory, "Pairing"));
    Check(restoredPairing.GetDevice(phoneToken)?.Id == phone.Id, "Device identity stays stable across restarts");
    var legacyDirectory = Path.Combine(testDirectory, "LegacyPairing");
    Directory.CreateDirectory(legacyDirectory);
    await File.WriteAllTextAsync(Path.Combine(legacyDirectory, "trusted-devices.json"), JsonSerializer.Serialize(new[] { new { Name = "Existing phone", TokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(phoneToken))), CreatedUtc = DateTimeOffset.UtcNow } }));
    var migrated = new PairingService(legacyDirectory);
    Check(migrated.IsValid(phoneToken) && !string.IsNullOrEmpty(migrated.GetDevice(phoneToken)?.Id), "Upgrading preserves existing pairing cookies and assigns stable IDs");
    state.Enabled = false;
    Check((await client.GetAsync("/api/files")).IsSuccessStatusCode, "Transfers work independently of remote control being disabled");
    state.FileTransfersEnabled = false;
    Check((await client.GetAsync("/api/files")).StatusCode == HttpStatusCode.ServiceUnavailable && (await Upload("disabled.txt", [1])).StatusCode == HttpStatusCode.ServiceUnavailable && (await client.GetAsync($"/api/files/{offer.Id}/download")).StatusCode == HttpStatusCode.ServiceUnavailable, "The file-transfer switch blocks listing, uploads, and downloads");
    state.FileTransfersEnabled = true;
    Check((await client.DeleteAsync($"/api/files/{offer.Id}")).IsSuccessStatusCode && !File.Exists(Path.Combine(options.OutgoingDirectory, offer.Id + ".data")), "Dismissing an offer deletes only its shared copy");
    Check(File.Exists(sourcePath), "Original laptop files remain untouched");
    var revokeOffer = await transfers.ShareAsync(sourcePath, tablet.Id);
    pairing.Revoke(tablet.Id);
    Check((await otherClient.GetAsync($"/api/files/{revokeOffer.Id}/download")).StatusCode == HttpStatusCode.Unauthorized, "Revoking a device immediately blocks new file requests");
    transfers.StopSharingAll();
    Check(!Directory.EnumerateFiles(options.OutgoingDirectory).Any(), "Stop sharing removes all outgoing snapshots and metadata");
    var expiredOffer = await transfers.ShareAsync(sourcePath, phone.Id);
    await File.WriteAllTextAsync(Path.Combine(options.OutgoingDirectory, expiredOffer.Id + ".json"), JsonSerializer.Serialize(expiredOffer with { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-1) }));
    using (var restored = new FileTransferService(options, pairing, state, NullLogger<FileTransferService>.Instance))
        Check(restored.GetSharedFiles(phone.Id).Count == 0 && !File.Exists(Path.Combine(options.OutgoingDirectory, expiredOffer.Id + ".data")), "Expired outgoing shares are removed on restart");
    Console.WriteLine($"\nAll {passed} checks passed.");
}
finally { await app.StopAsync(); }

public sealed record TestPairRequest(string? Code, string? DeviceName);

public sealed class WaitingStream : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    { await Task.Delay(Timeout.Infinite, cancellationToken); return 0; }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
