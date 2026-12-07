namespace Nekomata.Core.Guardian.Voice;

/// <summary>
/// The "JARVIS finish": the voice is still Kokoro, made on the PC; this only shapes how it sounds. A touch lower and
/// slower (played back at a slightly lower rate), cleaned of rumble, a little more presence, levelled so it sits evenly,
/// faintly doubled and given a short, tight room - a system voice that seems to come from the building rather than a
/// headset. All done here on the samples; nothing goes anywhere. Pure, so it's tested.
/// </summary>
public static class VoiceFinish
{
    public sealed record Settings(bool Finish = true, double Pitch = 0.965, double RoomMix = 0.12, double Doubling = 0.22);

    public const int KokoroRate = 24000;

    /// <summary>Kokoro's output (a WAV, or bare 24 kHz mono 16-bit samples) in, a WAV out.</summary>
    public static byte[] Apply(byte[] audio, Settings s)
    {
        if (!s.Finish || audio.Length < 4) return audio;
        var (samples, rate) = Decode(audio);
        if (samples.Length == 0) return audio;
        var processed = Process(samples, rate, s);
        var outRate = (int)Math.Round(rate * Math.Clamp(s.Pitch, 0.85, 1.05));
        return EncodeWav(processed, outRate);
    }

    public static float[] Process(float[] input, int rate, Settings s)
    {
        var x = (float[])input.Clone();
        Biquad(x, HighPass(rate, 90, 0.707));                    // rumble and breath pops out
        Biquad(x, Peaking(rate, 3500, 1.0, 3.0));                // presence: clearer at low volume
        Biquad(x, Peaking(rate, 220, 0.9, 1.5));                 // a little body
        Compress(x, rate, thresholdDb: -20, ratio: 3, attackMs: 5, releaseMs: 120);
        var wet = Room(x, rate);
        var y = new float[x.Length + (int)(rate * 0.12)];        // room tail
        var doubleDelay = (int)(rate * 0.014);
        for (var i = 0; i < y.Length; i++)
        {
            var dry = i < x.Length ? x[i] : 0f;
            var dbl = i - doubleDelay >= 0 && i - doubleDelay < x.Length ? x[i - doubleDelay] : 0f;
            var room = i < wet.Length ? wet[i] : 0f;
            y[i] = dry + (float)s.Doubling * dbl + (float)s.RoomMix * room;
        }
        Normalise(y, peakDb: -1.0);
        return y;
    }

    // ---- WAV ----------------------------------------------------------------------------------------------------

    public static (float[] Samples, int Rate) Decode(byte[] audio)
    {
        if (audio.Length >= 44 && audio[0] == 'R' && audio[1] == 'I' && audio[2] == 'F' && audio[3] == 'F')
        {
            int channels = 1, rate = KokoroRate, bits = 16, pos = 12;
            while (pos + 8 <= audio.Length)
            {
                var id = System.Text.Encoding.ASCII.GetString(audio, pos, 4);
                var size = BitConverter.ToInt32(audio, pos + 4);
                var body = pos + 8;
                if (id == "fmt ")
                {
                    channels = BitConverter.ToInt16(audio, body + 2);
                    rate = BitConverter.ToInt32(audio, body + 4);
                    bits = BitConverter.ToInt16(audio, body + 14);
                }
                else if (id == "data")
                {
                    if (bits != 16) return ([], rate);
                    var length = Math.Min(size, audio.Length - body);
                    return (ToFloats(audio, body, length, Math.Max(1, (int)channels)), rate);
                }
                pos = body + size + (size & 1);
            }
            return ([], rate);
        }
        return (ToFloats(audio, 0, audio.Length, 1), KokoroRate);
    }

    public static byte[] EncodeWav(float[] samples, int rate)
    {
        var data = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            var v = (short)Math.Clamp(Math.Round(samples[i] * 32767.0), short.MinValue, short.MaxValue);
            data[2 * i] = (byte)(v & 0xFF);
            data[2 * i + 1] = (byte)((v >> 8) & 0xFF);
        }
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(36 + data.Length); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(data.Length); w.Write(data);
        w.Flush();
        return ms.ToArray();
    }

    private static float[] ToFloats(byte[] audio, int offset, int length, int channels)
    {
        var frames = length / 2 / channels;
        var result = new float[frames];
        for (var f = 0; f < frames; f++)
        {
            float sum = 0;
            for (var c = 0; c < channels; c++)
                sum += BitConverter.ToInt16(audio, offset + 2 * (f * channels + c)) / 32768f;
            result[f] = sum / channels;
        }
        return result;
    }

    // ---- DSP ----------------------------------------------------------------------------------------------------

    private readonly record struct Coefficients(double B0, double B1, double B2, double A1, double A2);

    private static Coefficients HighPass(int rate, double hz, double q)
    {
        var w = 2 * Math.PI * hz / rate; var a = Math.Sin(w) / (2 * q); var c = Math.Cos(w); var a0 = 1 + a;
        return new((1 + c) / 2 / a0, -(1 + c) / a0, (1 + c) / 2 / a0, -2 * c / a0, (1 - a) / a0);
    }

    private static Coefficients Peaking(int rate, double hz, double q, double gainDb)
    {
        var A = Math.Pow(10, gainDb / 40); var w = 2 * Math.PI * hz / rate; var a = Math.Sin(w) / (2 * q); var c = Math.Cos(w);
        var a0 = 1 + a / A;
        return new((1 + a * A) / a0, -2 * c / a0, (1 - a * A) / a0, -2 * c / a0, (1 - a / A) / a0);
    }

    private static void Biquad(float[] x, Coefficients k)
    {
        double x1 = 0, x2 = 0, y1 = 0, y2 = 0;
        for (var i = 0; i < x.Length; i++)
        {
            var y = k.B0 * x[i] + k.B1 * x1 + k.B2 * x2 - k.A1 * y1 - k.A2 * y2;
            x2 = x1; x1 = x[i]; y2 = y1; y1 = y;
            x[i] = (float)y;
        }
    }

    private static void Compress(float[] x, int rate, double thresholdDb, double ratio, double attackMs, double releaseMs)
    {
        var attack = Math.Exp(-1.0 / (rate * attackMs / 1000));
        var release = Math.Exp(-1.0 / (rate * releaseMs / 1000));
        double env = 0;
        for (var i = 0; i < x.Length; i++)
        {
            var level = Math.Abs(x[i]);
            env = level > env ? attack * env + (1 - attack) * level : release * env + (1 - release) * level;
            var db = 20 * Math.Log10(Math.Max(env, 1e-6));
            var over = db - thresholdDb;
            if (over > 0) x[i] *= (float)Math.Pow(10, -(over - over / ratio) / 20);
        }
    }

    /// <summary>A short, tight room (Schroeder: four combs into two all-passes).</summary>
    private static float[] Room(float[] x, int rate)
    {
        int[] combMs = [29, 37, 41, 43];
        var output = new float[x.Length + (int)(rate * 0.12)];
        foreach (var ms in combMs)
        {
            var d = rate * ms / 1000; var buf = new float[d]; var idx = 0;
            for (var i = 0; i < output.Length; i++)
            {
                var input = i < x.Length ? x[i] : 0f;
                var y = buf[idx];
                buf[idx] = input + 0.62f * y;
                idx = (idx + 1) % d;
                output[i] += y / combMs.Length;
            }
        }
        foreach (var ms in new[] { 5, 1.7 })
        {
            var d = Math.Max(1, (int)(rate * ms / 1000)); var buf = new float[d]; var idx = 0;
            for (var i = 0; i < output.Length; i++)
            {
                var b = buf[idx]; var y = -0.6f * output[i] + b;
                buf[idx] = output[i] + 0.6f * y;
                idx = (idx + 1) % d;
                output[i] = y;
            }
        }
        return output;
    }

    private static void Normalise(float[] x, double peakDb)
    {
        var peak = 0f;
        foreach (var v in x) peak = Math.Max(peak, Math.Abs(v));
        if (peak < 1e-5f) return;
        var gain = (float)(Math.Pow(10, peakDb / 20) / peak);
        for (var i = 0; i < x.Length; i++) x[i] *= gain;
    }
}

/// <summary>Voice names and blends: "lewis", "bm_lewis", "george and lewis", "70% george 30% lewis".</summary>
public static class VoiceSpec
{
    public static readonly IReadOnlyDictionary<string, string> Voices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["george"] = "bm_george", ["lewis"] = "bm_lewis", ["daniel"] = "bm_daniel", ["fable"] = "bm_fable",
        ["emma"] = "bf_emma", ["isabella"] = "bf_isabella", ["alice"] = "bf_alice", ["lily"] = "bf_lily",
    };

    /// <summary>Kokoro voice ids with weights (summing to 1), or empty when no known voice is named.</summary>
    public static IReadOnlyList<(string Voice, float Weight)> Parse(string text)
    {
        var t = text.ToLowerInvariant();
        var found = new List<(string Voice, int Index, float? Percent)>();
        foreach (var (name, id) in Voices)
        {
            var m = System.Text.RegularExpressions.Regex.Match(t, $@"(?:(?<p>\d{{1,3}})\s*%?\s*(?:of\s+)?)?\b(?:{name}|{id})\b(?:\s*(?<q>\d{{1,3}})\s*%)?");
            if (!m.Success) continue;
            float? pct = m.Groups["p"].Success ? float.Parse(m.Groups["p"].Value) : m.Groups["q"].Success ? float.Parse(m.Groups["q"].Value) : null;
            found.Add((id, m.Index, pct));
        }
        if (found.Count == 0) return [];
        found = found.OrderBy(f => f.Index).ToList();
        if (found.Count == 1) return [(found[0].Voice, 1f)];
        // "george and lewis" with no numbers: mostly the first, a little of the second.
        var weights = found.All(f => f.Percent is null)
            ? found.Select((f, i) => i == 0 ? 0.7f : 0.3f / (found.Count - 1)).ToList()
            : found.Select(f => f.Percent ?? 0f).ToList();
        var total = weights.Sum();
        if (total <= 0) return [(found[0].Voice, 1f)];
        return found.Select((f, i) => (f.Voice, weights[i] / total)).ToList();
    }

    public static string Describe(IReadOnlyList<(string Voice, float Weight)> blend) =>
        blend.Count == 1 ? Name(blend[0].Voice) : string.Join(" + ", blend.Select(b => $"{Math.Round(b.Weight * 100)}% {Name(b.Voice)}"));

    public static string Name(string id) => Voices.FirstOrDefault(v => v.Value == id).Key is { } k
        ? char.ToUpperInvariant(k[0]) + k[1..] : id;

    /// <summary>Stored form: "bm_george:0.7,bm_lewis:0.3".</summary>
    public static string Store(IReadOnlyList<(string Voice, float Weight)> blend) =>
        string.Join(",", blend.Select(b => $"{b.Voice}:{b.Weight.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}"));

    public static IReadOnlyList<(string Voice, float Weight)> Load(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return [];
        var list = new List<(string, float)>();
        foreach (var part in stored.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bits = part.Split(':');
            if (bits[0].Length == 0) continue;
            var w = bits.Length > 1 && float.TryParse(bits[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : 1f;
            list.Add((bits[0], w));
        }
        return list;
    }
}
