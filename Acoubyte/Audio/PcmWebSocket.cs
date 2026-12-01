using System.Buffers.Binary;
using System.Net.WebSockets;

namespace Acoubyte.Audio;

internal static class PcmWebSocket
{
    public const string Subprotocol = "acoubyte.pcm-f32le.v1";
    public const string Path = "/pcm";
    public const int SampleRate = 12000;
    public const int FrameMilliseconds = 20;
    public const int SamplesPerFrame = SampleRate * FrameMilliseconds / 1000;
    public const int BytesPerFrame = SamplesPerFrame * sizeof(float);
    public const int ConsolePort = 8760;
    public const int FirstPcmPort = 8761;
    public const string DefaultEndpoint = "ws://127.0.0.1:8761/pcm";

    public static async ValueTask<bool> ReceiveAsync(WebSocket socket, byte[] frame, CancellationToken token)
    {
        int written = 0;
        byte[]? overflow = null;
        do
        {
            // Allow an empty final fragment even when the preceding fragment filled the frame.
            Memory<byte> target = written == frame.Length ? (overflow ??= new byte[1]) : frame.AsMemory(written);
            ValueWebSocketReceiveResult part = await socket.ReceiveAsync(target, token).ConfigureAwait(false);
            if (part.MessageType == WebSocketMessageType.Close)
                return false;
            if (part.MessageType != WebSocketMessageType.Binary)
                throw new InvalidDataException("PCM WebSocket 仅接受二进制消息。");
            written += part.Count;
            if (written > frame.Length || (part.EndOfMessage && written != frame.Length))
                throw new InvalidDataException("PCM WebSocket 消息长度不符。");
            if (part.EndOfMessage)
                return true;
        } while (true);
    }

    public static void Decode(ReadOnlySpan<byte> bytes, Span<float> samples)
    {
        foreach (ref float sample in samples)
        {
            float value = BinaryPrimitives.ReadSingleLittleEndian(bytes);
            sample = float.IsFinite(value) ? Math.Clamp(value, -1, 1) : 0;
            bytes = bytes[sizeof(float)..];
        }
    }

    public static void Encode(ReadOnlySpan<float> samples, Span<byte> bytes)
    {
        foreach (float sample in samples)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes, sample);
            bytes = bytes[sizeof(float)..];
        }
    }
}
