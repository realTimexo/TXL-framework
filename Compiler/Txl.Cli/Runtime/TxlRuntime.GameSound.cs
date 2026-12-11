#nullable enable
using System;
using System.IO;

namespace TxlRuntime;

/// <summary>Creates the built-in game sounds as small WAV files in memory.</summary>
public static class TxlSynth
{
    public static byte[]? Create(string name)
    {
        // (start frequency, end frequency, seconds, noise amount)
        (double From, double To, double Seconds, double Noise)? shape = name switch
        {
            "hit" => (220, 90, 0.12, 0.5), "hurt" => (300, 80, 0.25, 0.3), "swing" => (600, 250, 0.09, 0.8), "pickup" => (660, 1320, 0.14, 0),
            "chest" => (330, 990, 0.35, 0), "door" => (150, 100, 0.2, 0.2), "locked" => (130, 120, 0.18, 0), "jump" => (250, 600, 0.15, 0),
            "magic" => (400, 1600, 0.45, 0.1), "quest" => (520, 1040, 0.4, 0), "levelup" => (440, 1760, 0.6, 0), "thunder" => (70, 30, 1.0, 0.9),
            _ => null
        };
        if (shape is not { } s) return null;
        const int rate = 22050;
        var count = (int)(rate * s.Seconds);
        var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write("RIFF"u8); w.Write(36 + count * 2); w.Write("WAVE"u8); w.Write("fmt "u8);
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(count * 2);
        var random = new Random(name.Length);
        double phase = 0;
        for (var i = 0; i < count; i++)
        {
            var t = (double)i / count;
            phase += (s.From + (s.To - s.From) * t) / rate;
            var tone = phase % 1 < 0.5 ? 0.5 : -0.5;
            var value = tone * (1 - s.Noise) + (random.NextDouble() - 0.5) * s.Noise;
            w.Write((short)(value * (1 - t) * 14000));
        }
        w.Flush();
        return stream.ToArray();
    }
}
