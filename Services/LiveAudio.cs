using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using NAudio.Wave;

namespace RemoteDeck;

internal static class LiveAudio
{
    public static async Task StreamAsync(WebSocket socket, CancellationTokenSource lifetime)
    {
        var token = lifetime.Token;
        // Keep only recent packets if the wireless connection falls behind.
        var packets = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(3)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
        using var capture = new WasapiLoopbackCapture();
        var format = capture.WaveFormat is WaveFormatExtensible extended
            ? extended.ToStandardWaveFormat() : capture.WaveFormat;
        var floating = format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32;
        if (!floating && !(format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 16))
            throw new NotSupportedException("Unsupported playback format.");

        capture.DataAvailable += (_, data) =>
        {
            if (data.BytesRecorded == 0 || token.IsCancellationRequested) return;
            var packet = new byte[floating ? data.BytesRecorded / 2 : data.BytesRecorded];
            if (floating)
            {
                var samples = MemoryMarshal.Cast<byte, short>(packet.AsSpan());
                var input = MemoryMarshal.Cast<byte, float>(data.Buffer.AsSpan(0, data.BytesRecorded));
                for (var i = 0; i < samples.Length; i++)
                    samples[i] = (short)(Math.Clamp(input[i], -1f, 1f) * short.MaxValue);
            }
            else
            {
                Buffer.BlockCopy(data.Buffer, 0, packet, 0, data.BytesRecorded);
            }
            packets.Writer.TryWrite(packet);
        };
        capture.RecordingStopped += (_, args) => packets.Writer.TryComplete(args.Exception);
        var header = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            rate = format.SampleRate, channels = format.Channels
        });
        await socket.SendAsync(header, WebSocketMessageType.Text, true, token);
        token.ThrowIfCancellationRequested();
        capture.StartRecording();
        var closed = socket.ReceiveAsync(new byte[1].AsMemory(), token).AsTask();
        var sender = SendAsync();
        try
        {
            await Task.WhenAny(closed, sender);
        }
        finally
        {
            lifetime.Cancel();
            await Task.WhenAll(closed, sender);
        }

        async Task SendAsync()
        {
            await foreach (var packet in packets.Reader.ReadAllAsync(token))
            {
                token.ThrowIfCancellationRequested();
                await socket.SendAsync(packet, WebSocketMessageType.Binary, true, token);
            }
        }
    }
}
