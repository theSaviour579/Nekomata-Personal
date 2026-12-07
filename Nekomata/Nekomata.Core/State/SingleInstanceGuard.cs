using System.Security.Cryptography;
using System.Text;

namespace Nekomata.Core.State;

/// <summary>
/// FU10: one Nekomata desktop per profile. A named mutex, keyed on the profile (state) folder so an isolated test profile
/// (a different %LOCALAPPDATA%) runs independently, and scoped to the signed-in Windows session ("Local\"). It is taken
/// before anything else starts: the start-up coordinator, the database, state writes and background jobs.
///
/// A second launch only signals the owner to bring its window forward, through a named event that carries no data, so
/// nothing can be asked of the running instance but "show yourself" (no general IPC, no commands). It then exits.
///
/// Unexpected termination: Windows releases a dead owner's mutex as abandoned, and the next launch takes it over
/// (<see cref="RecoveredFromAbandoned"/>). This guard is separate from the per-file state mutexes (A1.2), which keep their
/// own names and still coordinate every state write.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly Mutex? _mutex;
    private EventWaitHandle? _activation;
    private RegisteredWaitHandle? _listener;
    private bool _disposed;

    private SingleInstanceGuard(string name, Mutex? mutex, bool isOwner, bool recovered)
    {
        Name = name;
        _mutex = mutex;
        IsOwner = isOwner;
        RecoveredFromAbandoned = recovered;
    }

    /// <summary>The mutex name for a profile folder.</summary>
    public string Name { get; }

    /// <summary>This process owns the profile and should start normally.</summary>
    public bool IsOwner { get; }

    /// <summary>The previous owner ended without releasing (crash, killed): ownership was taken over.</summary>
    public bool RecoveredFromAbandoned { get; }

    public static string NameFor(string profileFolder) =>
        "Local\\Nekomata.Desktop." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.GetFullPath(profileFolder).TrimEnd('\\', '/').ToUpperInvariant())))[..32];

    private static string ActivationNameFor(string name) => name + ".Activate";

    /// <summary>
    /// Tries to own the profile. <paramref name="wait"/> covers a previous instance that is still closing (an update or a
    /// deployment restarting the app). Must be disposed on the thread that acquired it.
    /// </summary>
    public static SingleInstanceGuard TryAcquire(string profileFolder, TimeSpan wait)
    {
        var name = NameFor(profileFolder);
        Mutex mutex;
        try { mutex = new Mutex(initiallyOwned: false, name); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException or PlatformNotSupportedException)
        {
            // No named mutex available (unusual sandbox): start rather than refuse to run; the state mutexes still protect writes.
            System.Diagnostics.Debug.WriteLine($"Single-instance guard unavailable ({ex.GetType().Name}); starting without it.");
            return new SingleInstanceGuard(name, null, isOwner: true, recovered: false);
        }

        bool owner, recovered = false;
        try { owner = mutex.WaitOne(wait); }
        catch (AbandonedMutexException) { owner = true; recovered = true; }
        if (!owner)
        {
            mutex.Dispose();
            return new SingleInstanceGuard(name, null, isOwner: false, recovered: false);
        }

        var guard = new SingleInstanceGuard(name, mutex, isOwner: true, recovered);
        try { guard._activation = new EventWaitHandle(false, EventResetMode.AutoReset, ActivationNameFor(name)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException or PlatformNotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Single-instance activation unavailable ({ex.GetType().Name}).");
        }
        return guard;
    }

    /// <summary>Owner only: calls <paramref name="onActivate"/> (on a pool thread) each time a second launch asks to be shown.</summary>
    public void ListenForActivation(Action onActivate)
    {
        if (!IsOwner || _activation is null || _listener is not null) return;
        _listener = ThreadPool.RegisterWaitForSingleObject(_activation, (_, timedOut) =>
        {
            if (timedOut || _disposed) return;
            try { onActivate(); } catch { /* bringing a window forward must never take the owner down */ }
        }, null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <summary>Second launch: asks the owner to bring its window forward. False if no owner answered within the wait
    /// (it may still be starting, or it has just closed).</summary>
    public bool SignalOwner(TimeSpan wait)
    {
        if (!OperatingSystem.IsWindows()) return false; // named events are Windows-only; the desktop is Windows
        var until = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(ActivationNameFor(Name), out var existing))
                    using (existing) return existing.Set();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { return false; }
            if (DateTime.UtcNow >= until) return false;
            Thread.Sleep(100);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _listener?.Unregister(null);
        _activation?.Dispose();
        if (_mutex is null) return;
        try { _mutex.ReleaseMutex(); }
        catch (ApplicationException) { } // released from another thread or never owned: the handle closes below either way
        _mutex.Dispose();
    }
}
