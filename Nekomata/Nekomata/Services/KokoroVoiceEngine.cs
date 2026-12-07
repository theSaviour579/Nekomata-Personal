using System.IO;
using System.Reflection;

namespace Nekomata.UI.Services;

/// <summary>
/// Guardian's spoken voice, generated on this PC by Kokoro (KokoroSharp, MIT; Kokoro-82M model and voices, Apache 2.0).
/// One natural British voice for every line, and nothing sent to the cloud (AI-use policy). The model (~320 MB)
/// downloads once on first use; until it's loaded the other voices carry on. The voice can be changed with
/// Guardian:Voice in appsettings (British: bm_george, bm_lewis, bm_daniel, bm_fable; bf_emma, bf_isabella, bf_alice, bf_lily).
///
/// KokoroSharp is reached by type name rather than compiled against its namespaces, so a library update that moves
/// a namespace can't break Nekomata's build; anything unexpected simply leaves this engine unavailable.
/// </summary>
public sealed class KokoroVoiceEngine
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private object? _synthesizer;
    private object? _voice;
    private MethodInfo? _synthesize;
    private Task? _loading;
    private MethodInfo? _getVoice;
    private MethodInfo? _mix;
    private string _voiceName;

    public KokoroVoiceEngine(string? voiceName) => _voiceName = string.IsNullOrWhiteSpace(voiceName) ? "bm_george" : voiceName.Trim();

    /// <summary>Speaking rate (1 = Kokoro's normal); used when the installed KokoroSharp exposes a speed setting.</summary>
    public float Speed { get; set; } = 0.96f;

    /// <summary>The "JARVIS finish" applied to every line (Settings switch "jarvis-voice").</summary>
    public Nekomata.Core.Guardian.Voice.VoiceFinish.Settings Finish { get; set; } = new();

    /// <summary>A voice or a blend ("bm_george:0.7,bm_lewis:0.3") resolved to KokoroSharp's voice object, or null.</summary>
    public object? ResolveVoice(IReadOnlyList<(string Voice, float Weight)> blend)
    {
        if (_getVoice is null || blend.Count == 0) return null;
        try
        {
            object? Get(string id) => _getVoice.Invoke(null, new object?[] { id }.Concat(_getVoice.GetParameters().Skip(1).Select(_ => Type.Missing)).ToArray());
            if (blend.Count == 1) return Get(blend[0].Voice);
            if (_mix is null) return Get(blend.OrderByDescending(b => b.Weight).First().Voice); // this KokoroSharp can't blend: use the main voice
            var elementType = _mix.GetParameters()[0].ParameterType.GetElementType()!;
            var items = Array.CreateInstance(elementType, blend.Count);
            for (var i = 0; i < blend.Count; i++) items.SetValue(Activator.CreateInstance(elementType, Get(blend[i].Voice), blend[i].Weight), i);
            return _mix.Invoke(null, [items]);
        }
        catch (Exception ex)
        {
            LastError = (ex.InnerException ?? ex).GetBaseException().Message;
            return null;
        }
    }

    public bool CanBlend => _mix is not null;

    /// <summary>Switches Guardian's voice. False (and no change) when the voice can't be loaded.</summary>
    public bool SetVoice(IReadOnlyList<(string Voice, float Weight)> blend)
    {
        var voice = ResolveVoice(blend);
        if (voice is null) return false;
        _voice = voice;
        _voiceName = Nekomata.Core.Guardian.Voice.VoiceSpec.Store(blend);
        Status = $"ready ({_voiceName})";
        return true;
    }

    public bool Ready => _synthesizer is not null && _voice is not null && _synthesize is not null;
    public string Status { get; private set; } = "not started";
    public string VoiceName => _voiceName;
    public string LastError { get; private set; } = "";

    /// <summary>Loads (downloading the first time) in the background. Safe to call repeatedly.</summary>
    public Task WarmUpAsync() => _loading ??= Task.Run(Load);

    /// <summary>After a failed load, lets <see cref="WarmUpAsync"/> try again (the start-up retry calls this). Does nothing
    /// unless the last load failed.</summary>
    public void ResetForRetry()
    {
        if (!Failed) return;
        _loading = null;
        Status = "retrying";
    }

    /// <summary>True once loading has finished and failed (until <see cref="ResetForRetry"/>).</summary>
    public bool Failed => Status.StartsWith("unavailable", StringComparison.Ordinal);

    /// <summary>Waits (up to the timeout) for the model to finish loading, so the first lines after start-up
    /// are spoken by Kokoro rather than by a stand-in voice.</summary>
    public async Task<bool> WaitReadyAsync(TimeSpan timeout)
    {
        if (Ready || Failed) return Ready;
        await Task.WhenAny(WarmUpAsync(), Task.Delay(timeout));
        return Ready;
    }

    private void Load()
    {
        try
        {
            Status = "loading";
            var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "KokoroSharp")
                           ?? Assembly.Load("KokoroSharp");
            var synthType = Find(assembly, "KokoroWavSynthesizer");
            var managerType = Find(assembly, "KokoroVoiceManager");

            // The CPU package ships the model and voices with the app. The parameterless/default overload tries to
            // download the model from GitHub, which fails on restricted corporate networks even though it is present.
            var assetDirectory = Path.GetDirectoryName(assembly.Location) ?? AppContext.BaseDirectory;
            var modelPath = Path.Combine(assetDirectory, "kokoro.onnx");
            var voicesPath = Path.Combine(assetDirectory, "voices");
            if (!File.Exists(modelPath)) throw new FileNotFoundException("The bundled Kokoro model was not found.", modelPath);
            if (!Directory.Exists(voicesPath)) throw new DirectoryNotFoundException($"The bundled Kokoro voices were not found: {voicesPath}");

            var loadVoices = managerType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "LoadVoicesFromPath" && m.GetParameters() is [{ ParameterType: var type }] && type == typeof(string));
            loadVoices?.Invoke(null, [voicesPath]);

            var load = synthType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.Name == "LoadModel" && m.ReturnType == synthType && m.GetParameters().Length >= 1 &&
                            m.GetParameters()[0].ParameterType == typeof(string) && m.GetParameters().Skip(1).All(p => p.IsOptional))
                .OrderBy(m => m.GetParameters().Length).First();
            _synthesizer = load.Invoke(null, new object?[] { modelPath }
                .Concat(load.GetParameters().Skip(1).Select(_ => Type.Missing)).ToArray());

            _getVoice = managerType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == "GetVoice" && m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType == typeof(string));
            // Blending, if this KokoroSharp has it: Mix(params (KokoroVoice, float)[]).
            _mix = managerType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "Mix" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsArray &&
                                     m.GetParameters()[0].ParameterType.GetElementType()!.Name.StartsWith("ValueTuple", StringComparison.Ordinal));
            var blend = Nekomata.Core.Guardian.Voice.VoiceSpec.Load(_voiceName);
            _voice = ResolveVoice(blend.Count > 0 ? blend : [(_voiceName, 1f)])
                     ?? _getVoice.Invoke(null, new object?[] { "bm_george" }.Concat(_getVoice.GetParameters().Skip(1).Select(_ => Type.Missing)).ToArray());

            _synthesize = synthType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.Name == "Synthesize" && m.ReturnType == typeof(byte[]) && m.GetParameters().Length >= 2 &&
                            m.GetParameters()[0].ParameterType == typeof(string) && m.GetParameters().Skip(2).All(p => p.IsOptional))
                .OrderBy(m => m.GetParameters().Length).First();
            Status = $"ready ({_voiceName})";
        }
        catch (Exception ex)
        {
            _synthesizer = null;
            Status = "unavailable: " + (ex.InnerException ?? ex).GetBaseException().Message;
            CrashLog.Write("Kokoro voice", ex);
        }
    }

    /// <summary>WAV audio for one chunk of text, or null if the engine isn't ready or failed.</summary>
    /// <param name="voice">A voice from <see cref="ResolveVoice"/> for a one-off (a sample); the current voice otherwise.</param>
    /// <param name="finish">The finish for this line; the current one otherwise.</param>
    public async Task<byte[]?> SynthesizeAsync(string text, object? voice = null, Nekomata.Core.Guardian.Voice.VoiceFinish.Settings? finish = null)
    {
        if (!Ready) return null;
        text = Nekomata.Core.Guardian.KokoroText.Prepare(text);
        if (text.Length == 0) return null;
        await _gate.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                var args = new object?[] { text, voice ?? _voice }.Concat(_synthesize!.GetParameters().Skip(2).Select(ExtraArgument)).ToArray();
                var audio = _synthesize.Invoke(_synthesizer, args) as byte[];
                return audio is null ? null : Nekomata.Core.Guardian.Voice.VoiceFinish.Apply(audio, finish ?? Finish);
            });
        }
        catch (Exception ex)
        {
            LastError = (ex.InnerException ?? ex).GetBaseException().Message;
            CrashLog.Write("Kokoro synthesis", ex);
            return null;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Optional synthesis arguments: a pipeline config with a Speed gets ours; anything else keeps its default.</summary>
    private object? ExtraArgument(ParameterInfo parameter)
    {
        try
        {
            var type = parameter.ParameterType;
            var speed = type.GetProperty("Speed") ?? type.GetProperty("SpeedRate");
            if (speed is { CanWrite: true } && type.IsClass && type.GetConstructor(Type.EmptyTypes) is not null)
            {
                var config = Activator.CreateInstance(type);
                speed.SetValue(config, Convert.ChangeType(Speed, speed.PropertyType));
                return config;
            }
        }
        catch { /* fall back to the default */ }
        return Type.Missing;
    }

    private static Type Find(Assembly assembly, string name) =>
        assembly.GetTypes().FirstOrDefault(t => t.Name == name) ?? throw new InvalidOperationException($"{name} not found in KokoroSharp");
}
