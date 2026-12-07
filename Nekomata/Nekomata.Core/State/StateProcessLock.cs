using System.Security.Cryptography;
using System.Text;

namespace Nekomata.Core.State;

/// <summary>
/// Cross-process coordination for one state file (A1.2). A named mutex per full path (case-insensitive), scoped to the
/// signed-in Windows session, so two Nekomata desktop processes - which can happen, there is no single-instance guard -
/// can't interleave a read-modify-write of the same file. Used inside the per-process lock, on the same thread, and held
/// only for the read, the mutation and the commit. Nothing is written to disk for it.
/// </summary>
/// <remarks>
/// An abandoned mutex (its holder crashed mid-update) is treated as acquired: the file itself is only ever replaced
/// atomically, so whatever is on disk is a complete earlier or later version and the next update starts from it.
/// </remarks>
public sealed class StateProcessLock : IDisposable
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly Mutex? _mutex;

    private StateProcessLock(Mutex? mutex, bool acquired)
    {
        _mutex = mutex;
        Acquired = acquired;
    }

    public bool Acquired { get; }

    public static string NameFor(string fullPath) =>
        "Local\\Nekomata.State." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant())))[..32];

    public static StateProcessLock Acquire(string fullPath, TimeSpan timeout)
    {
        Mutex mutex;
        try { mutex = new Mutex(initiallyOwned: false, NameFor(fullPath)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException or PlatformNotSupportedException)
        {
            // No named mutex available (unusual sandbox): fall back to the per-process lock alone, as in A1.1.
            System.Diagnostics.Debug.WriteLine($"State cross-process lock unavailable ({ex.GetType().Name}); per-process lock only.");
            return new StateProcessLock(null, acquired: true);
        }
        bool acquired;
        try { acquired = mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) mutex.Dispose();
        return new StateProcessLock(acquired ? mutex : null, acquired);
    }

    public void Dispose()
    {
        if (_mutex is null) return;
        try { _mutex.ReleaseMutex(); }
        catch (ApplicationException) { } // not owned (should not happen); never let release mask the real outcome
        _mutex.Dispose();
    }
}
