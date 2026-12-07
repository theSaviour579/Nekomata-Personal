using Nekomata.Core.Guardian.Voice;

namespace Nekomata.UI.ViewModels;

// Guardian's voice style. All local: Kokoro voices on this PC, shaped by the JARVIS finish (Core VoiceFinish).
//   "try voice Lewis" / "try George and Lewis"   a sample line in that voice (or blend), Guardian's voice unchanged
//   "compare voices"                             the four British male voices, one after another
//   "use voice Lewis" / "use a blend of George and Lewis" / "use 60% George 40% Lewis"   switch and remember it
//   "JARVIS finish on/off" (also the Settings switch "jarvis-voice")   the pacing and audio treatment
public partial class MainViewModel
{
    private const string VoiceSampleLine =
        "Good morning, sir. All systems are online. You have three meetings today, and your inbox is quiet. Shall I bring up the brief?";

    private VoiceFinish.Settings CurrentFinish => new(Finish: FeatureOn("jarvis-voice"));

    /// <summary>At start-up and when settings change: the remembered voice and finish.</summary>
    private void ApplyVoiceStyle()
    {
        if (_guardianSpeech is null) return;
        var kokoro = _guardianSpeech.Kokoro;
        kokoro.Finish = CurrentFinish;
        kokoro.Speed = FeatureOn("jarvis-voice") ? 0.96f : 1f;
        var blend = VoiceSpec.Load(Prefs.Voice);
        if (blend.Count == 0) return;
        _ = Task.Run(async () =>
        {
            await kokoro.WaitReadyAsync(TimeSpan.FromMinutes(2));
            kokoro.SetVoice(blend);
        });
    }

    private async Task VoiceStyleAsync(string operation, string detail)
    {
        var blend = VoiceSpec.Parse(detail);
        switch (operation)
        {
            case "try":
                if (blend.Count == 0) { ShowPaletteResponse($"I don't know that voice. Try George, Lewis, Daniel or Fable."); return; }
                ShowPaletteResponse($"Sample: {VoiceSpec.Describe(blend)}{(FeatureOn("jarvis-voice") ? ", with the JARVIS finish" : "")}.");
                if (!await _guardianSpeech.SpeakSampleAsync(VoiceSampleLine, blend, CurrentFinish))
                    ShowPaletteResponse("The local voice isn't ready yet, or that voice couldn't be loaded. Try again in a minute.");
                return;

            case "compare":
                ShowPaletteResponse("Playing George, Lewis, Daniel and Fable in turn. Say \"use voice Lewis\" (or another) to keep one.");
                foreach (var name in new[] { "george", "lewis", "daniel", "fable" })
                {
                    var voice = VoiceSpec.Parse(name);
                    await _guardianSpeech.SpeakSampleAsync($"This is {char.ToUpperInvariant(name[0]) + name[1..]}. All systems are online, sir.", voice, CurrentFinish);
                    await Task.Delay(400);
                }
                return;

            case "use":
                if (blend.Count == 0) { ShowPaletteResponse("I don't know that voice. Try George, Lewis, Daniel or Fable, or a blend: use George and Lewis."); return; }
                if (blend.Count > 1 && !_guardianSpeech.Kokoro.CanBlend && _guardianSpeech.Kokoro.Ready)
                    ShowPaletteResponse("This version of the voice library can't blend voices, so I'll use the main one.");
                if (!_guardianSpeech.Kokoro.Ready || !_guardianSpeech.Kokoro.SetVoice(blend))
                {
                    ShowPaletteResponse("The local voice isn't ready yet, or that voice couldn't be loaded. Try again in a minute.");
                    return;
                }
                Prefs.Voice = VoiceSpec.Store(blend);
                SaveJson(GuardianPreferencesPath, Prefs);
                ShowPaletteResponse($"Voice set to {VoiceSpec.Describe(blend)}.");
                await SpeakGuardianAsync("Very good, sir. This is how I'll sound from now on.", true);
                return;

            case "finish-on" or "finish-off":
                Prefs.Features["jarvis-voice"] = operation == "finish-on";
                SaveJson(GuardianPreferencesPath, Prefs);
                ApplyVoiceStyle();
                ShowPaletteResponse(operation == "finish-on" ? "JARVIS finish on: slower, lower, and a touch of room." : "JARVIS finish off: Kokoro's plain voice.");
                await SpeakGuardianAsync(operation == "finish-on" ? "Finish engaged, sir." : "Back to my plain voice.", true);
                return;
        }
    }
}
