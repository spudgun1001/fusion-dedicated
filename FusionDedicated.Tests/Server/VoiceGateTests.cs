using System.IO.Compression;
using BonelabServerBrowser.Fusion;
using FusionDedicated.Protocol;
using FusionDedicated.Server;

namespace FusionDedicated.Tests.Server;

/// <summary>
/// Voice was three quarters of everything sent on a busy night, and Fusion sends a packet for
/// anything above a whisper. The gate drops packets with no speech and turns hiss into silence.
/// </summary>
public class VoiceGateTests
{
    private const byte Talker = 4;
    private static readonly DateTime Start = new(2026, 12, 30, 20, 0, 0, DateTimeKind.Utc);

    private static ServerConfig On() => new() { VoiceGateMeasureOnly = false };

    /// <summary>The A-law byte whose level is closest to this fraction of full scale.</summary>
    internal static byte Level(float fraction)
        => Enumerable.Range(0, 256).Select(b => (byte)b)
            .Where(b => VoiceGate.ALawToLinear(b) > 0)
            .MinBy(b => Math.Abs(VoiceGate.ALawToLinear(b) / 32768f - fraction));

    private static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.SmallestSize))
        {
            deflate.Write(data);
        }

        return output.ToArray();
    }

    private static byte[] Inflate(byte[] data)
    {
        using var deflate = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress);
        using var output = new MemoryStream();
        deflate.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>A voice message as Fusion sends it: route, sender, then the deflated A-law bytes.</summary>
    internal static byte[] Voice(byte[] alaw, byte sender = Talker)
    {
        var body = new FusionNetWriter(alaw.Length + 16);
        body.WriteBlock(Deflate(alaw));

        var message = new FusionNetWriter(alaw.Length + 32);
        message.Write(FusionProtocol.TagPlayerVoiceChat);
        message.Write((byte)3);
        message.Write((byte)1);
        message.WriteNullable(sender);
        message.WriteBlock(body.ToArray());

        return message.ToArray();
    }

    private static byte[] Samples(byte[] message)
    {
        var body = GateProtocol.TryReadBody(message, FusionProtocol.TagPlayerVoiceChat)!;
        var reader = new FusionNetReader(body);
        int length = reader.ReadInt32();

        return Inflate(reader.ReadRaw(length).ToArray());
    }

    internal static byte[] Filled(byte level, int count = 960) => Enumerable.Repeat(level, count).ToArray();

    /// <summary>Speech with a noisy floor between words, so Deflate cannot squeeze the floor on its own.</summary>
    private static byte[] Hissy(out int[] loudAt)
    {
        var random = new Random(1);
        var hiss = Enumerable.Range(0, 256).Select(b => (byte)b)
            .Where(b => Math.Abs(VoiceGate.ALawToLinear(b)) / 32768f < 0.002f).ToArray();
        var samples = Enumerable.Range(0, 960).Select(_ => hiss[random.Next(hiss.Length)]).ToArray();

        loudAt = Enumerable.Range(0, 960).Where(i => i % 7 == 0).ToArray();

        foreach (int i in loudAt)
        {
            samples[i] = Level(0.5f);
        }

        return samples;
    }

    [Fact]
    public void Samples_decode_as_Fusion_plays_them()
    {
        Assert.Equal(8, VoiceGate.ALawToLinear(0xD5));
        Assert.Equal(-8, VoiceGate.ALawToLinear(0x55));
        Assert.Equal(-5504, VoiceGate.ALawToLinear(0x00));
        Assert.Equal(32256, VoiceGate.ALawToLinear(0xAA));
        Assert.Equal(360, VoiceGate.ALawToLinear(0xC3));
    }

    [Fact]
    public void A_packet_with_no_speech_is_dropped()
    {
        var gate = new VoiceGate(On());

        Assert.Null(gate.Filter(Talker, Voice(Filled(Level(0.01f))), Start));
    }

    [Fact]
    public void A_packet_with_speech_is_kept()
    {
        var gate = new VoiceGate(On());

        Assert.NotNull(gate.Filter(Talker, Voice(Filled(Level(0.3f))), Start));
    }

    [Fact]
    public void A_quiet_packet_just_after_speech_is_kept_so_words_end_whole()
    {
        var gate = new VoiceGate(On());
        gate.Filter(Talker, Voice(Filled(Level(0.3f))), Start);

        Assert.NotNull(gate.Filter(Talker, Voice(Filled(Level(0.01f))), Start.AddMilliseconds(300)));
        Assert.Null(gate.Filter(Talker, Voice(Filled(Level(0.01f))), Start.AddMilliseconds(900)));
    }

    [Fact]
    public void Another_talker_speaking_does_not_hold_the_gate_open()
    {
        var gate = new VoiceGate(On());
        gate.Filter(9, Voice(Filled(Level(0.3f))), Start);

        Assert.Null(gate.Filter(Talker, Voice(Filled(Level(0.01f))), Start.AddMilliseconds(100)));
    }

    [Fact]
    public void Hiss_between_words_becomes_silence_and_the_packet_shrinks()
    {
        var gate = new VoiceGate(On());
        var original = Voice(Hissy(out var loudAt));

        var filtered = gate.Filter(Talker, original, Start)!;
        var samples = Samples(filtered);

        Assert.True(filtered.Length < original.Length * 0.6, $"{filtered.Length} of {original.Length}");
        Assert.All(loudAt, i => Assert.Equal(Level(0.5f), samples[i]));
        Assert.All(Enumerable.Range(0, 960).Except(loudAt), i => Assert.Equal(0xD5, samples[i]));
    }

    [Fact]
    public void Measuring_only_passes_every_packet_unchanged_and_counts_what_it_would_save()
    {
        var gate = new VoiceGate(new ServerConfig());
        var quiet = Voice(Filled(Level(0.01f)));
        var hissy = Voice(Hissy(out _));

        Assert.Same(quiet, gate.Filter(Talker, quiet, Start));
        Assert.Same(hissy, gate.Filter(Talker, hissy, Start.AddSeconds(5)));

        var tally = gate.TakeTally();

        Assert.Equal(2, tally.Packets);
        Assert.Equal(1, tally.Gated);
        Assert.Equal(quiet.Length, tally.GatedBytes);
        Assert.True(tally.SquelchSavedBytes > 0);
        Assert.Equal(0, gate.TakeTally().Packets);
    }

    [Fact]
    public void A_message_that_does_not_parse_passes_unchanged()
    {
        var gate = new VoiceGate(On());
        var junk = new byte[] { FusionProtocol.TagPlayerVoiceChat, 3, 1, 1, Talker, 0, 0, 0, 5, 1, 2 };

        Assert.Same(junk, gate.Filter(Talker, junk, Start));
    }

    [Fact]
    public void Zero_levels_turn_the_gate_and_the_squelch_off()
    {
        var gate = new VoiceGate(new ServerConfig { VoiceGateMeasureOnly = false, VoiceGateLevel = 0, VoiceSquelchLevel = 0 });
        var quiet = Voice(Filled(Level(0.01f)));

        Assert.Same(quiet, gate.Filter(Talker, quiet, Start));
    }
}
