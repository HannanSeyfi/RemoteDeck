using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace RemoteDeck;

public sealed class FileTransferOptions
{
    public const long MaxFileBytes = 10L * 1024 * 1024 * 1024;
    public string ReceivedDirectory { get; init; } = Path.Combine(GetDownloadsDirectory(), "RemoteDeck", "Received");
    public string OutgoingDirectory { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteDeck", "Outgoing");

    private static string GetDownloadsDirectory()
    {
        // Respect redirected Downloads folders on Windows.
        if (OperatingSystem.IsWindows())
        {
            var downloadsId = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            if (SHGetKnownFolderPath(ref downloadsId, 0, IntPtr.Zero, out var path) == 0)
            {
                try { return Marshal.PtrToStringUni(path)!; }
                finally { Marshal.FreeCoTaskMem(path); }
            }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags, IntPtr token, out IntPtr path);
}

public sealed record SharedFile(string Id, string DeviceId, string Name, long Size, DateTimeOffset CreatedUtc, DateTimeOffset ExpiresUtc);
public sealed record ReceivedFile(string Name, long Size);
public sealed class TransferException(string message, int statusCode) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed class FileTransferService : BackgroundService
{
    private readonly FileTransferOptions _options;
    private readonly PairingService _pairing;
    private readonly RemoteDeckState _state;
    private readonly ILogger<FileTransferService> _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, SharedFile> _shared = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _uploadSlots = new(2, 2);
    private readonly SemaphoreSlim _shareSlot = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private int _shareGeneration;
    public string ReceivedDirectory => _options.ReceivedDirectory;
    private string IncomingDirectory => Path.Combine(ReceivedDirectory, ".incoming");

    public FileTransferService(FileTransferOptions options, PairingService pairing, RemoteDeckState state, ILogger<FileTransferService> logger)
    {
        _options = options;
        _pairing = pairing;
        _state = state;
        _logger = logger;
        Directory.CreateDirectory(IncomingDirectory);
        Directory.CreateDirectory(_options.OutgoingDirectory);
        foreach (var path in Directory.EnumerateFiles(IncomingDirectory, "*.partial")) TryDelete(path);
        foreach (var path in Directory.EnumerateFiles(_options.OutgoingDirectory, "*.partial")) TryDelete(path);
        foreach (var path in Directory.EnumerateFiles(_options.OutgoingDirectory, "*.json"))
        {
            try
            {
                var file = JsonSerializer.Deserialize<SharedFile>(File.ReadAllText(path));
                if (file is not null && Guid.TryParseExact(file.Id, "N", out _) &&
                    Path.GetFileNameWithoutExtension(path) == file.Id && file.Name == SafeFileName(file.Name) &&
                    file.Size >= 0 && file.Size <= FileTransferOptions.MaxFileBytes &&
                    File.Exists(DataPath(file.Id)) && new FileInfo(DataPath(file.Id)).Length == file.Size)
                    _shared[file.Id] = file;
                else TryDelete(path);
            }
            catch (Exception error) when (error is IOException or JsonException or TransferException or UnauthorizedAccessException)
            {
                _logger.LogWarning(error, "Could not restore a shared file.");
                TryDelete(path);
            }
        }
        Cleanup();
        foreach (var path in Directory.EnumerateFiles(_options.OutgoingDirectory, "*.data"))
            if (!_shared.ContainsKey(Path.GetFileNameWithoutExtension(path))) TryDelete(path);
    }

    public IReadOnlyList<SharedFile> GetSharedFiles(string deviceId)
    {
        lock (_gate) return _shared.Values.Where(f => f.DeviceId == deviceId && f.ExpiresUtc > DateTimeOffset.UtcNow)
            .OrderByDescending(f => f.CreatedUtc).ToArray();
    }

    public (SharedFile File, FileStream Stream)? OpenDownload(string deviceId, string id)
    {
        lock (_gate)
        {
            if (!_shared.TryGetValue(id, out var file) || file.DeviceId != deviceId || file.ExpiresUtc <= DateTimeOffset.UtcNow) return null;
            try
            {
                // Delete-sharing permits dismissing an offer while a download finishes.
                return (file, new FileStream(DataPath(id), FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
            }
            catch (FileNotFoundException) { RemoveLocked(id); return null; }
        }
    }

    public bool Dismiss(string deviceId, string id)
    {
        lock (_gate)
        {
            if (!_shared.TryGetValue(id, out var file) || file.DeviceId != deviceId) return false;
            RemoveLocked(id);
            return true;
        }
    }

    public void StopSharingAll()
    {
        lock (_gate)
        {
            _shareGeneration++;
            foreach (var id in _shared.Keys.ToArray()) RemoveLocked(id);
        }
    }

    public async Task<SharedFile> ShareAsync(string sourcePath, string deviceId, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = linked.Token;
        if (!await _shareSlot.WaitAsync(0, token)) throw new TransferException("Another file is being prepared. Please wait.", 429);
        var id = Guid.NewGuid().ToString("N");
        var partialPath = Path.Combine(_options.OutgoingDirectory, id + ".partial");
        try
        {
            int generation;
            lock (_gate)
            {
                generation = _shareGeneration;
                if (_shared.Count >= 200) throw new TransferException("The sharing queue is full. Stop sharing old files first.", 429);
            }
            EnsureAllowed(deviceId);
            var name = SafeFileName(Path.GetFileName(sourcePath));
            long size;
            await using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                size = source.Length;
                ValidateSize(size);
                await using var destination = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await CopyAsync(source, destination, size, deviceId, token);
            }
            var now = DateTimeOffset.UtcNow;
            var file = new SharedFile(id, deviceId, name, size, now, now.AddHours(24));
            lock (_gate)
            {
                EnsureAllowed(deviceId);
                if (generation != _shareGeneration) throw new TransferException("Sharing was stopped.", 409);
                File.Move(partialPath, DataPath(id));
                try { File.WriteAllText(MetadataPath(id), JsonSerializer.Serialize(file)); }
                catch { TryDelete(DataPath(id)); throw; }
                _shared[id] = file;
            }
            return file;
        }
        finally { TryDelete(partialPath); _shareSlot.Release(); }
    }

    public async Task<ReceivedFile> ReceiveAsync(Stream source, string name, long size, string deviceId, CancellationToken cancellationToken)
    {
        name = SafeFileName(name);
        ValidateSize(size);
        EnsureAllowed(deviceId);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        if (!await _uploadSlots.WaitAsync(0, linked.Token)) throw new TransferException("Two uploads are already running. Try again shortly.", 429);
        var partialPath = Path.Combine(IncomingDirectory, Guid.NewGuid().ToString("N") + ".partial");
        try
        {
            await using (var destination = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await CopyAsync(source, destination, size, deviceId, linked.Token);
            }
            linked.Token.ThrowIfCancellationRequested();
            EnsureAllowed(deviceId);
            // Move without overwriting, including when simultaneous uploads have the same name.
            var stem = Path.GetFileNameWithoutExtension(name);
            var extension = Path.GetExtension(name);
            for (var suffix = 0; suffix < 10000; suffix++)
            {
                var candidate = suffix == 0 ? name : $"{stem} ({suffix}){extension}";
                var target = Path.Combine(ReceivedDirectory, candidate);
                try { File.Move(partialPath, target, false); return new ReceivedFile(candidate, size); }
                catch (IOException) when (File.Exists(target) || Directory.Exists(target)) { }
            }
            throw new TransferException("Too many files have this name. Rename the file and try again.", 409);
        }
        finally { TryDelete(partialPath); _uploadSlots.Release(); }
    }

    public static string SafeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name is "." or ".." ||
            name != name.Trim() || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)))
            throw new TransferException("This filename is not supported on Windows. Rename it and try again.", 400);
        var stem = name.Split('.')[0].TrimEnd();
        if (new[] { "CON", "PRN", "AUX", "NUL", "CLOCK$", "CONIN$", "CONOUT$" }.Contains(stem, StringComparer.OrdinalIgnoreCase) ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
             "123456789¹²³".Contains(stem[3])))
            throw new TransferException("This filename is reserved by Windows. Rename it and try again.", 400);
        return name;
    }

    private static void ValidateSize(long size)
    {
        if (size < 0 || size > FileTransferOptions.MaxFileBytes)
            throw new TransferException("Files can be up to 10 GB each.", 413);
    }

    private void EnsureAllowed(string deviceId)
    {
        if (!_state.FileTransfersEnabled) throw new TransferException("File transfers are disabled on the laptop.", 503);
        if (!_pairing.HasDevice(deviceId)) throw new TransferException("This device is no longer paired. Pair again to transfer files.", 401);
    }

    private async Task CopyAsync(Stream source, Stream destination, long expectedSize, string deviceId, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        long written = 0;
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, 64 * 1024), token)) != 0)
            {
                EnsureAllowed(deviceId);
                written += read;
                if (written > expectedSize) throw new TransferException("The file size changed during transfer. Try again.", 400);
                await destination.WriteAsync(buffer.AsMemory(0, read), token);
            }
            if (written != expectedSize) throw new TransferException("The transfer was interrupted. Please retry the file.", 400);
            EnsureAllowed(deviceId);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try { while (await timer.WaitForNextTickAsync(stoppingToken)) Cleanup(); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void Cleanup()
    {
        lock (_gate)
        {
            foreach (var file in _shared.Values.ToArray())
                if (file.ExpiresUtc <= DateTimeOffset.UtcNow || !_pairing.HasDevice(file.DeviceId)) RemoveLocked(file.Id);
        }
    }

    private void RemoveLocked(string id)
    {
        _shared.Remove(id);
        TryDelete(DataPath(id));
        TryDelete(MetadataPath(id));
    }
    private string DataPath(string id) => Path.Combine(_options.OutgoingDirectory, id + ".data");
    private string MetadataPath(string id) => Path.Combine(_options.OutgoingDirectory, id + ".json");
    private void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { _logger.LogWarning(error, "Could not clean up a transfer file."); }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _lifetime.Cancel();
        await base.StopAsync(cancellationToken);
    }
}
