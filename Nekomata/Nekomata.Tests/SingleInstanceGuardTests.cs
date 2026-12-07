using Nekomata.Core.State;
using Xunit;

namespace Nekomata.Tests;

/// <summary>FU10: duplicate launches, activation of the running instance, recovery after unexpected termination, and
/// isolation of profiles and of the A1.2 state mutexes.</summary>
public sealed class SingleInstanceGuardTests
{
    private static string NewProfile() => Path.Combine(Path.GetTempPath(), "nekomata-fu10-" + Guid.NewGuid().ToString("N"));

    /// <summary>Another "process": owns (or tries for) the guard on its own thread, since a mutex belongs to a thread.</summary>
    private sealed class OtherInstance : IDisposable
    {
        private readonly Thread _thread;
        private readonly ManualResetEventSlim _acquired = new();
        private readonly ManualResetEventSlim _release = new();
        private readonly bool _disposeOnRelease;
        public SingleInstanceGuard? Guard { get; private set; }
        public int Activations;

        public OtherInstance(string profile, bool listen = true, bool disposeOnRelease = true)
        {
            _disposeOnRelease = disposeOnRelease;
            _thread = new Thread(() =>
            {
                Guard = SingleInstanceGuard.TryAcquire(profile, TimeSpan.Zero);
                if (listen) Guard.ListenForActivation(() => Interlocked.Increment(ref Activations));
                _acquired.Set();
                _release.Wait();
                if (_disposeOnRelease) Guard.Dispose(); // otherwise the thread ends still holding it: "killed"
            }) { IsBackground = true };
            _thread.Start();
            Assert.True(_acquired.Wait(TimeSpan.FromSeconds(5)));
        }

        public void End() { _release.Set(); Assert.True(_thread.Join(TimeSpan.FromSeconds(5))); }
        public void Dispose() { if (_thread.IsAlive) End(); }
    }

    [Fact]
    public void A_second_launch_is_not_the_owner_and_activates_the_running_instance()
    {
        var profile = NewProfile();
        using var first = new OtherInstance(profile);
        Assert.True(first.Guard!.IsOwner);

        using var second = SingleInstanceGuard.TryAcquire(profile, TimeSpan.Zero);
        Assert.False(second.IsOwner);
        Assert.True(second.SignalOwner(TimeSpan.FromSeconds(2)));

        var until = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref first.Activations) == 0 && DateTime.UtcNow < until) Thread.Sleep(20);
        Assert.Equal(1, Volatile.Read(ref first.Activations));
        Assert.False(first.Guard.RecoveredFromAbandoned);
    }

    [Fact]
    public void Ownership_passes_on_after_a_clean_exit()
    {
        var profile = NewProfile();
        var first = new OtherInstance(profile);
        first.End();

        using var next = SingleInstanceGuard.TryAcquire(profile, TimeSpan.Zero);
        Assert.True(next.IsOwner);
        Assert.False(next.RecoveredFromAbandoned);
    }

    [Fact]
    public void Ownership_is_recovered_after_unexpected_termination()
    {
        var profile = NewProfile();
        var crashed = new OtherInstance(profile, disposeOnRelease: false);
        Assert.True(crashed.Guard!.IsOwner);
        crashed.End(); // the owning thread is gone without releasing: Windows marks the mutex abandoned

        using var next = SingleInstanceGuard.TryAcquire(profile, TimeSpan.Zero);
        Assert.True(next.IsOwner);
        Assert.True(next.RecoveredFromAbandoned);
    }

    [Fact]
    public async Task A_launch_waits_for_an_instance_that_is_closing()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var profile = NewProfile();
        var closing = new OtherInstance(profile);
        var releaser = Task.Run(async () => { await Task.Delay(300, cancellation); closing.End(); }, cancellation);

        // The mutex is thread-affine: acquire and release it before the first await can move the test to another thread.
        using (var next = SingleInstanceGuard.TryAcquire(profile, TimeSpan.FromSeconds(5)))
            Assert.True(next.IsOwner);
        await releaser;
    }

    [Fact]
    public void Profiles_are_isolated_and_state_mutexes_are_untouched()
    {
        var live = NewProfile();
        var test = NewProfile();
        using var owner = new OtherInstance(live);

        using var isolated = SingleInstanceGuard.TryAcquire(test, TimeSpan.Zero);
        Assert.True(isolated.IsOwner); // an isolated test profile runs alongside

        // The A1.2 per-file state mutex for a file in the owned profile is still free to take.
        var stateFile = Path.Combine(live, "needs-you-keep.json");
        Assert.NotEqual(StateProcessLock.NameFor(stateFile), owner.Guard!.Name);
        using var stateLock = StateProcessLock.Acquire(stateFile, TimeSpan.FromSeconds(1));
        Assert.True(stateLock.Acquired);
    }
}
