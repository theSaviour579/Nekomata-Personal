using Nekomata.Core.Guardian.Commands;
using Nekomata.Core.Guardian.Voice;
using Xunit;

namespace Nekomata.Tests;

public sealed class VoiceFinishTests
{
    private static byte[] Raw(float[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            var v = (short)(samples[i] * 32767);
            bytes[2 * i] = (byte)(v & 0xFF); bytes[2 * i + 1] = (byte)((v >> 8) & 0xFF);
        }
        return bytes;
    }

    private static float[] Tone(int n, double hz = 220, double amp = 0.5) =>
        Enumerable.Range(0, n).Select(i => (float)(amp * Math.Sin(2 * Math.PI * hz * i / 24000))).ToArray();

    [Fact]
    public void Off_leaves_the_audio_alone()
    {
        var raw = Raw(Tone(2400));
        Assert.Same(raw, VoiceFinish.Apply(raw, new VoiceFinish.Settings(Finish: false)));
    }

    [Fact]
    public void Finish_makes_a_wav_a_touch_lower_with_a_tail_and_safe_levels()
    {
        var input = Tone(24000);
        var wav = VoiceFinish.Apply(Raw(input), new VoiceFinish.Settings());
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        var (samples, rate) = VoiceFinish.Decode(wav);
        Assert.Equal((int)Math.Round(24000 * 0.965), rate);            // played slower and lower
        Assert.True(samples.Length > input.Length);                    // the room's short tail
        Assert.True(samples.Max(Math.Abs) <= 0.9f);                    // peaks at -1 dBFS, never clipped
        Assert.DoesNotContain(samples, float.IsNaN);
    }

    [Fact]
    public void Silence_stays_silent_and_wav_input_is_read()
    {
        var silent = VoiceFinish.Apply(Raw(new float[4800]), new VoiceFinish.Settings());
        Assert.All(VoiceFinish.Decode(silent).Samples, s => Assert.Equal(0f, s));
        var wavIn = VoiceFinish.EncodeWav(Tone(1200), 24000);
        var (decoded, rate) = VoiceFinish.Decode(wavIn);
        Assert.Equal((1200, 24000), (decoded.Length, rate));
    }

    [Fact]
    public void Voice_names_and_blends()
    {
        Assert.Equal(new[] { ("bm_lewis", 1f) }, VoiceSpec.Parse("lewis"));
        var blend = VoiceSpec.Parse("george and lewis");
        Assert.Equal(("bm_george", 0.7f), (blend[0].Voice, (float)Math.Round(blend[0].Weight, 2)));
        Assert.Equal("70% George + 30% Lewis", VoiceSpec.Describe(blend));
        var weighted = VoiceSpec.Parse("60% george 40% daniel");
        Assert.Equal("60% George + 40% Daniel", VoiceSpec.Describe(weighted));
        Assert.Equal("bm_george:0.6,bm_daniel:0.4", VoiceSpec.Store(weighted));
        Assert.Equal(weighted, VoiceSpec.Load("bm_george:0.6,bm_daniel:0.4"));
        Assert.Empty(VoiceSpec.Parse("morgan freeman"));
    }

    [Theory]
    [InlineData("try voice lewis", "try", "lewis")]
    [InlineData("try the daniel voice", "try", "daniel")]
    [InlineData("compare voices", "compare", "")]
    [InlineData("use voice lewis", "use", "lewis")]
    [InlineData("use a blend of george and lewis", "use", "george and lewis")]
    [InlineData("switch to the fable voice", "use", "fable")]
    [InlineData("jarvis finish off", "finish-off", "")]
    public void Parses(string text, string op, string detail)
    {
        var m = GuardianCommandParser.Parse(text);
        Assert.Equal((GuardianCommandIntent.VoiceStyle, op, detail), (m.Intent, m.Argument, m.Detail));
    }

    [Fact]
    public void Ordinary_commands_are_untouched()
    {
        Assert.Equal(GuardianCommandIntent.Desktop, GuardianCommandParser.Parse("switch to teams").Intent);
        Assert.Equal(GuardianCommandIntent.Music, GuardianCommandParser.Parse("play some music").Intent);
    }
}
