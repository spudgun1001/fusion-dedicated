using System.Buffers.Binary;
using System.IO.Compression;
using BonelabServerBrowser.Fusion;
using FusionDedicated.Protocol;

namespace FusionDedicated.Server;

/// <summary>What the gate did, or would have done, since it was last asked.</summary>
public sealed record VoiceGateTally(int Packets, long Bytes, int Gated, long GatedBytes, long SquelchSavedBytes, int[] Loudness);

/// <summary>
/// Drops voice packets with no speech in them and turns the hiss between words into silence.
/// Fusion sends voice as A-law samples squeezed with Deflate, so silence costs almost nothing.
/// </summary>
public sealed class VoiceGate
{
    /// <summary>The A-law byte for the smallest positive level. A run of it deflates to a few bytes.</summary>
    private const byte Silence = 0xD5;

    /// <summary>A packet is far larger than this once inflated only if somebody built it to hurt the server.</summary>
    private const int MaxSamples = 65536;

    /// <summary>Upper edges of the loudness bands in the minute line, as fractions of full scale.</summary>
    public static readonly float[] Bands = { 0.01f, 0.02f, 0.04f, 0.08f, 0.16f };

    private readonly ServerConfig _config;
    private readonly Dictionary<byte, DateTime> _lastSpoke = new();
    private readonly object _lock = new();

    private int _packets;
    private int _gated;
    private long _bytes;
    private long _gatedBytes;
    private long _squelchSaved;
    private int[] _loudness = new int[Bands.Length + 1];

    public VoiceGate(ServerConfig config) => _config = config;

    /// <summary>G.711 A-law expansion, matching the table Fusion decodes with.</summary>
    public static short ALawToLinear(byte value)
    {
        int a = value ^ 0x55;
        int t = (a & 0x0F) << 4;
        int segment = (a & 0x70) >> 4;

        t = segment switch
        {
            0 => t + 8,
            1 => t + 0x108,
            _ => (t + 0x108) << (segment - 1),
        };

        return (short)((a & 0x80) != 0 ? t : -t);
    }

    /// <summary>The message to relay, a smaller copy of it, or null when it holds no speech.</summary>
    public byte[]? Filter(byte talker, byte[] message, DateTime now)
    {
        float gateLevel = _config.VoiceGateLevel;
        float squelchLevel = _config.VoiceSquelchLevel;

        if ((gateLevel <= 0 && squelchLevel <= 0) || Read(message) is not var (prefixLength, samples))
        {
            return message;
        }

        int peak = 0;

        foreach (byte sample in samples)
        {
            peak = Math.Max(peak, Math.Abs((int)ALawToLinear(sample)));
        }

        float loudness = peak / 32768f;
        bool gated;

        lock (_lock)
        {
            bool spoke = gateLevel <= 0 || loudness >= gateLevel;

            if (spoke)
            {
                _lastSpoke[talker] = now;
            }

            gated = !spoke && !(_lastSpoke.TryGetValue(talker, out var last)
                                && now - last < TimeSpan.FromMilliseconds(_config.VoiceGateHoldMs));
        }

        byte[] result = !gated && squelchLevel > 0
            ? Squelch(message, prefixLength, samples, squelchLevel) ?? message
            : message;

        lock (_lock)
        {
            _packets++;
            _bytes += message.Length;
            _loudness[Array.FindIndex(Bands, edge => loudness < edge) is var band and >= 0 ? band : Bands.Length]++;

            if (gated)
            {
                _gated++;
                _gatedBytes += message.Length;
            }
            else
            {
                _squelchSaved += message.Length - result.Length;
            }
        }

        if (_config.VoiceGateMeasureOnly)
        {
            return message;
        }

        return gated ? null : result;
    }

    public void Forget(byte talker)
    {
        lock (_lock)
        {
            _lastSpoke.Remove(talker);
        }
    }

    public VoiceGateTally TakeTally()
    {
        lock (_lock)
        {
            var tally = new VoiceGateTally(_packets, _bytes, _gated, _gatedBytes, _squelchSaved, _loudness);

            _packets = 0;
            _gated = 0;
            _bytes = 0;
            _gatedBytes = 0;
            _squelchSaved = 0;
            _loudness = new int[Bands.Length + 1];

            return tally;
        }
    }

    /// <summary>
    /// Where the outer payload length sits, and the samples. The payload is Fusion's byte array:
    /// a big-endian length and the deflated A-law bytes.
    /// </summary>
    private static (int PrefixLength, byte[] Samples)? Read(byte[] message)
    {
        if (GateProtocol.TryReadBody(message, FusionProtocol.TagPlayerVoiceChat) is not { Length: >= 4 } body
            || BinaryPrimitives.ReadInt32BigEndian(body) != body.Length - 4)
        {
            return null;
        }

        try
        {
            using var deflate = new DeflateStream(new MemoryStream(body, 4, body.Length - 4), CompressionMode.Decompress);
            var samples = new byte[MaxSamples];
            int count = 0;
            int read;

            while ((read = deflate.Read(samples, count, MaxSamples - count)) > 0)
            {
                count += read;

                if (count == MaxSamples)
                {
                    return null;
                }
            }

            return count == 0 ? null : (message.Length - body.Length - 4, samples[..count]);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The message with hiss sent as silence, or null when that would not make it smaller.</summary>
    private static byte[]? Squelch(byte[] message, int prefixLength, byte[] samples, float level)
    {
        int floor = (int)(level * 32768f);
        var quiet = (byte[])samples.Clone();
        bool changed = false;

        for (int i = 0; i < quiet.Length; i++)
        {
            if (quiet[i] != Silence && Math.Abs((int)ALawToLinear(quiet[i])) < floor)
            {
                quiet[i] = Silence;
                changed = true;
            }
        }

        if (!changed)
        {
            return null;
        }

        using var packed = new MemoryStream();

        using (var deflate = new DeflateStream(packed, CompressionLevel.SmallestSize))
        {
            deflate.Write(quiet);
        }

        var voice = packed.ToArray();
        var rebuilt = new FusionNetWriter(prefixLength + voice.Length + 8);
        rebuilt.WriteRaw(message.AsSpan(0, prefixLength));
        rebuilt.Write(voice.Length + 4);
        rebuilt.WriteBlock(voice);

        var result = rebuilt.ToArray();

        return result.Length < message.Length ? result : null;
    }
}
