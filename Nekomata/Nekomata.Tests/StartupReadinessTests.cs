using System.Collections.Concurrent;
using Nekomata.Core.Operations;
using Xunit;

namespace Nekomata.Tests;

/// <summary>Start-up orchestration: ordering, delayed readiness, transient failure with bounded backoff, degraded
/// operation and recovery without a restart.</summary>
public sealed class StartupReadinessTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static readonly StartupRetryPolicy Fast =
        new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30), 3, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(5));

    /// <summary>Backoff waits complete at once (recorded); the slow degraded interval never does, so only RetryNow wakes it.</summary>
    private sealed class FakeDelays
    {
        public ConcurrentQueue<TimeSpan> Requested { get; } = new();
        public Task Delay(TimeSpan wait, CancellationToken token)
        {
            Requested.Enqueue(wait);
            return wait >= TimeSpan.FromMinutes(1) ? Task.Delay(Timeout.InfiniteTimeSpan, token) : Task.CompletedTask;
        }
    }

    private static async Task Eventually(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > until) Assert.Fail($"Timed out waiting for: {what}");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Startup_success_marks_ready_and_settles()
    {
        using var startup = new StartupReadiness(delay: new FakeDelays().Delay);
        startup.Register("database", "Database", _ => Task.FromResult("schema current"), Fast);
        startup.Register("calendar", "Calendar", _ => Task.FromResult("12 events loaded"), Fast);
        startup.RegisterNotConfigured("spotify", "Spotify", "not set up");

        var settled = await startup.WaitAllSettledAsync(Wait, TestContext.Current.CancellationToken);

        Assert.All(settled, s => Assert.True(s.IsSettled));
        Assert.True(startup.IsReady("database"));
        Assert.Equal("12 events loaded", startup.Status("calendar")!.Detail);
        Assert.NotNull(startup.Status("calendar")!.ReadySince);
        Assert.False(startup.IsReady("spotify"));
        Assert.Equal("Database ready · Calendar ready · Spotify not set up", startup.Summary());
    }

    [Fact]
    public async Task Delayed_readiness_holds_dependants_until_the_dependency_is_ready()
    {
        using var startup = new StartupReadiness(delay: new FakeDelays().Delay);
        var database = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerCalls = 0;
        startup.Register("database", "Database", _ => database.Task, Fast);
        startup.Register("worker", "Worker", _ => { Interlocked.Increment(ref workerCalls); return Task.FromResult("3 components reporting"); },
            Fast, dependsOn: ["database"]);

        Assert.False(await startup.WaitReadyAsync("database", TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken));
        Assert.Equal(StartupState.Starting, startup.Status("database")!.State);
        Assert.Equal(StartupState.Waiting, startup.Status("worker")!.State);
        Assert.Equal("waiting for database", startup.Status("worker")!.Detail);
        Assert.Equal(0, workerCalls);

        database.SetResult("schema current");

        Assert.True(await startup.WaitReadyAsync("worker", Wait, TestContext.Current.CancellationToken));
        Assert.True(startup.IsReady("database"));
        Assert.Equal(1, workerCalls);
    }

    [Fact]
    public async Task Transient_failures_are_retried_with_bounded_backoff_then_succeed()
    {
        var delays = new FakeDelays();
        using var startup = new StartupReadiness(delay: delays.Delay);
        var states = new ConcurrentQueue<StartupState>();
        startup.Changed += s => { if (s.Name == "calendar") states.Enqueue(s.State); };
        var attempts = 0;
        startup.Register("calendar", "Calendar", _ =>
            ++attempts <= 2 ? Task.FromException<string>(new HttpRequestException("Calendar endpoint unreachable")) : Task.FromResult("ok"),
            Fast);

        Assert.True(await startup.WaitReadyAsync("calendar", Wait, TestContext.Current.CancellationToken));

        Assert.Equal(3, attempts);
        Assert.Equal(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4) }, delays.Requested.ToArray());
        Assert.Contains(StartupState.Retrying, states);
        Assert.DoesNotContain(StartupState.Degraded, states);
        var status = startup.Status("calendar")!;
        Assert.Equal(0, status.Failures);
        Assert.Equal("", status.LastError);
    }

    [Fact]
    public void Backoff_doubles_up_to_the_cap_then_falls_back_to_the_slow_interval()
    {
        var policy = new StartupRetryPolicy(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60), 6, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(15));
        Assert.Equal(
            new[] { 5, 10, 20, 40, 60, 120, 120 },
            Enumerable.Range(1, 7).Select(n => (int)policy.DelayAfter(n).TotalSeconds).ToArray());
        Assert.Equal(TimeSpan.FromSeconds(60), new StartupRetryPolicy(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60), 100,
            TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(15)).DelayAfter(90)); // no overflow far into the budget
    }

    [Fact]
    public async Task Exhausted_budget_degrades_the_component_and_its_dependants_then_recovers_without_restart()
    {
        using var startup = new StartupReadiness(delay: new FakeDelays().Delay);
        var databaseUp = false;
        startup.Register("database", "Database", _ => databaseUp ? Task.FromResult("ok") : Task.FromException<string>(new TimeoutException("connect timed out")), Fast);
        startup.Register("worker", "Worker", _ => Task.FromResult("reporting"), Fast, dependsOn: ["database"]);

        var settled = await startup.WaitAllSettledAsync(Wait, TestContext.Current.CancellationToken);
        var database = settled.Single(s => s.Name == "database");
        Assert.Equal(StartupState.Degraded, database.State);
        Assert.Equal(3, database.Failures);
        Assert.Equal("connect timed out", database.LastError);
        Assert.Equal(StartupState.Degraded, settled.Single(s => s.Name == "worker").State); // held: it can't work without the database
        Assert.Contains("unavailable", startup.Summary());

        databaseUp = true;
        startup.RetryNow("database"); // what "self check" or the header status does

        Assert.True(await startup.WaitReadyAsync("database", Wait, TestContext.Current.CancellationToken));
        Assert.True(await startup.WaitReadyAsync("worker", Wait, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Degraded_components_keep_retrying_on_the_slow_interval()
    {
        var delays = new FakeDelays();
        using var startup = new StartupReadiness(delay: delays.Delay);
        startup.Register("voice", "Voice", _ => Task.FromException<string>(new InvalidOperationException("No audio output device is available yet.")), Fast);

        await Eventually(() => startup.Status("voice")!.State == StartupState.Degraded, "voice degraded");
        await Eventually(() => delays.Requested.Count == 3, "three backoff waits");

        Assert.Equal(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromMinutes(2) }, delays.Requested.ToArray());
        Assert.Equal("next attempt in 2 min", startup.Status("voice")!.Detail);
    }

    [Fact]
    public async Task A_lost_component_is_reconnected_and_becomes_ready_again()
    {
        using var startup = new StartupReadiness(delay: new FakeDelays().Delay);
        var calls = 0;
        startup.Register("calendar", "Calendar", _ => Task.FromResult($"load {Interlocked.Increment(ref calls)}"), Fast);
        Assert.True(await startup.WaitReadyAsync("calendar", Wait, TestContext.Current.CancellationToken));

        startup.ReportLost("calendar", "HTTP 503 from Graph");

        await Eventually(() => calls == 2 && startup.IsReady("calendar"), "halo reconnected");
        Assert.Equal("load 2", startup.Status("calendar")!.Detail);

        startup.ReportLost("unknown", "ignored");               // unknown components are ignored
        startup.RegisterNotConfigured("spotify", "Spotify", "not set up");
        startup.ReportLost("spotify", "ignored");                // as are components that were never ready
        Assert.Equal(StartupState.NotConfigured, startup.Status("spotify")!.State);
    }

    [Fact]
    public async Task A_hung_attempt_times_out_and_is_retried()
    {
        using var startup = new StartupReadiness(delay: new FakeDelays().Delay);
        var policy = Fast with { AttemptTimeout = TimeSpan.FromMilliseconds(100) };
        var attempts = 0;
        startup.Register("worker", "Worker", ct =>
            ++attempts == 1 ? Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None).ContinueWith(_ => "never") : Task.FromResult("reporting"),
            policy);

        Assert.True(await startup.WaitReadyAsync("worker", Wait, TestContext.Current.CancellationToken));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task First_result_returns_after_the_first_failure_without_waiting_for_the_budget()
    {
        using var startup = new StartupReadiness(delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
        startup.Register("database", "Database", _ => Task.FromException<string>(new TimeoutException("no route to host")), Fast);

        var first = await startup.WaitFirstResultAsync("database", Wait, TestContext.Current.CancellationToken);

        Assert.NotNull(first);
        Assert.False(first.IsReady);
        Assert.Equal(StartupState.Retrying, first.State);
        Assert.Equal(1, first.Failures);
        Assert.Equal("no route to host", first.LastError);
    }

    [Fact]
    public void Registration_rejects_duplicates_and_unknown_dependencies()
    {
        using var startup = new StartupReadiness(delay: new FakeDelays().Delay);
        startup.Register("database", "Database", _ => Task.FromResult("ok"), Fast);
        Assert.Throws<InvalidOperationException>(() => startup.Register("database", "Database", _ => Task.FromResult("ok")));
        Assert.Throws<InvalidOperationException>(() => startup.Register("worker", "Worker", _ => Task.FromResult("ok"), dependsOn: ["queue"]));
    }

    [Fact]
    public void Worker_health_needs_a_recent_report()
    {
        var now = new DateTimeOffset(2026, 12, 4, 8, 0, 0, TimeSpan.Zero);
        Assert.Contains("hasn't reported any health", Assert.Throws<InvalidOperationException>(() => StartupProbes.DescribeWorkerHealth([], now)).Message);
        var stopped = Assert.Throws<InvalidOperationException>(() => StartupProbes.DescribeWorkerHealth([now.AddHours(-20), now.AddHours(-21)], now));
        Assert.Contains("hasn't reported for 20 hours", stopped.Message);
        Assert.StartsWith("2 components reporting", StartupProbes.DescribeWorkerHealth([now.AddMinutes(-3), now.AddHours(-2)], now));
    }

    [Fact]
    public void Connection_failures_are_transient_and_bugs_are_not()
    {
        Assert.True(StartupProbes.IsTransientConnectionFailure(new System.Net.Sockets.SocketException(10061)));
        Assert.True(StartupProbes.IsTransientConnectionFailure(new InvalidOperationException("wrapped", new TimeoutException())));
        Assert.True(StartupProbes.IsTransientConnectionFailure(new HttpRequestException("reset")));
        Assert.False(StartupProbes.IsTransientConnectionFailure(new InvalidOperationException("Sequence contains no elements")));
        Assert.False(StartupProbes.IsTransientConnectionFailure(new NullReferenceException()));
    }
}
