using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Nekomata.Core.Operations;
using Nekomata.UI.Services;

namespace Nekomata.UI.ViewModels;

// Start-up reliability. The voice is registered here and retried with bounded backoff; once its fast budget is spent it
// is marked degraded: Guardian carries on without it, says so in Needs you and in the header, and keeps retrying slowly so
// it recovers without a restart. Anything spoken waits for it, and the boot systems check waits for it to settle. "Self
// check" or the header status retries at once. (Personal keeps its workspace locally, so there is no database to wait for.)
public partial class MainViewModel
{
    public const string StartupVoice = "voice";

    private StartupReadiness? _startupReadiness;
    private StartupReadiness Startup => _startupReadiness ??= _services.GetRequiredService<StartupReadiness>();


    [ObservableProperty] private string startupStatus = "";
    [ObservableProperty] private string startupStatusLabel = "";
    [ObservableProperty] private bool showStartupStatus;

    private static readonly StartupRetryPolicy VoicePolicy =
        new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60), 4, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4));

    private void InitialiseStartupReadiness()
    {
        var startup = Startup;
        startup.Changed += OnStartupComponentChanged;

        if (!startup.IsRegistered(StartupVoice))
            startup.Register(StartupVoice, "Voice", ProbeVoiceAsync, VoicePolicy);

        UpdateStartupStatus();
    }

    // Kokoro loaded and an audio output to play it on. A failed load is reset and tried again on the next attempt.
    private async Task<string> ProbeVoiceAsync(CancellationToken cancellationToken)
    {
        var kokoro = _guardianSpeech.Kokoro;
        if (kokoro.Failed) kokoro.ResetForRetry();
        await kokoro.WarmUpAsync().WaitAsync(cancellationToken);
        if (!kokoro.Ready) throw new InvalidOperationException($"Kokoro {kokoro.Status}");
        if (!GuardianSpeechService.AudioOutputAvailable) throw new InvalidOperationException("No audio output device is available yet.");
        return $"Kokoro {kokoro.Status}";
    }

    private void OnStartupComponentChanged(StartupComponentStatus status)
    {
        if (System.Windows.Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => OnStartupComponentChanged(status));
            return;
        }
        try
        {
            UpdateStartupStatus();

            if (status.State == StartupState.Ready)
            {
                ResolveAttentionByPrefix($"startup:{status.Name}:");
                ResolveAttentionByPrefix($"selfcheck:{status.Label.ToLowerInvariant()}:");
                Beat($"startup-{status.Name}", true, status.Detail);
                Think($"{status.Label} ready: {status.Detail}");
            }
            else if (status.State == StartupState.Degraded && !status.Optional)
            {
                var why = status.LastError.Length > 0 ? status.LastError : status.Detail;
                Beat($"startup-{status.Name}", false, why);
                RaiseAttention($"startup:{status.Name}:{DateTimeOffset.Now:yyyyMMdd}", "Guardian", "Warning", $"{status.Label} unavailable",
                    $"{why}. {StartupDegradedEffect(status.Name)} I'm still retrying every couple of minutes; say \"self check\" to retry now.",
                    "self_check");
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Start-up status update failed safely: {ex.Message}"); }
    }

    private static string StartupDegradedEffect(string name) => name switch
    {
        StartupVoice => "Until it's ready I'll show everything on screen rather than speak.",
        _ => "Guardian is carrying on without it.",
    };

    private void UpdateStartupStatus()
    {
        var all = Startup.Snapshot();
        StartupStatus = Startup.Summary();
        var degraded = all.Where(s => s.State == StartupState.Degraded && !s.Optional).Select(s => s.Label).ToList();
        var pending = all.Where(s => s.State is StartupState.Starting or StartupState.Retrying or StartupState.Waiting).Select(s => s.Label).ToList();
        ShowStartupStatus = degraded.Count > 0 || pending.Count > 0;
        StartupStatusLabel = degraded.Count > 0 ? $"DEGRADED · {string.Join(", ", degraded).ToUpperInvariant()}"
            : pending.Count > 0 ? $"STARTING · {string.Join(", ", pending).ToUpperInvariant()}" : "";
    }

    /// <summary>Header status button: try everything that isn't ready again now.</summary>
    [RelayCommand]
    private void RetryStartup()
    {
        Think("Retrying the connections that aren't ready");
        Startup.RetryAllNow();
    }

    /// <summary>
    /// Nothing is spoken until the voice is genuinely ready (Kokoro loaded and an audio output present). Just after start-up
    /// a line waits for it (briefly when the user asked for something, longer for Guardian's own lines such as the greeting);
    /// if the voice isn't ready by then, or is degraded, the line stays on screen only.
    /// </summary>
    private async Task<bool> VoiceReadyForSpeechAsync()
    {
        if (!Startup.IsRegistered(StartupVoice) || Startup.IsReady(StartupVoice)) return true;
        var current = Startup.Status(StartupVoice);
        if (current?.State != StartupState.Degraded)
        {
            var wait = IsSpeechSolicited() ? TimeSpan.FromSeconds(20) : TimeSpan.FromMinutes(3);
            current = await Startup.WaitSettledAsync(StartupVoice, wait);
        }
        if (current?.IsReady == true) return true;
        Think("Voice not ready yet, so this is on screen only");
        return false;
    }
}
