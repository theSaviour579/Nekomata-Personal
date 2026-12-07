namespace Nekomata.Core.Operations;

/// <summary>Where one start-up dependency has got to.</summary>
public enum StartupState
{
    /// <summary>Waiting for another component it depends on.</summary>
    Waiting,
    /// <summary>First attempt in progress.</summary>
    Starting,
    /// <summary>An attempt failed; the next one is scheduled within the fast-retry budget.</summary>
    Retrying,
    Ready,
    /// <summary>The fast-retry budget is spent (or a dependency is degraded). Guardian carries on without it and keeps
    /// retrying slowly, so it recovers without a restart.</summary>
    Degraded,
    /// <summary>Not set up on this PC; nothing to wait for.</summary>
    NotConfigured,
}

/// <summary>
/// Bounded exponential backoff: <see cref="Initial"/> doubling up to <see cref="Max"/> for the first
/// <see cref="FastAttempts"/> failures, then one attempt every <see cref="SlowInterval"/> while degraded.
/// Each attempt is cut off after <see cref="AttemptTimeout"/>.
/// </summary>
public sealed record StartupRetryPolicy(TimeSpan Initial, TimeSpan Max, int FastAttempts, TimeSpan SlowInterval, TimeSpan AttemptTimeout)
{
    public static StartupRetryPolicy Default { get; } =
        new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30), 6, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(30));

    /// <summary>The wait after the <paramref name="failures"/>th consecutive failure (1-based).</summary>
    public TimeSpan DelayAfter(int failures)
    {
        if (failures >= FastAttempts) return SlowInterval;
        var exponent = Math.Clamp(failures - 1, 0, 20);
        var ticks = Initial.Ticks * (1L << exponent);
        return ticks <= 0 || ticks > Max.Ticks ? Max : TimeSpan.FromTicks(ticks);
    }
}

/// <summary>A snapshot of one component, for the status line and the self-check.</summary>
public sealed record StartupComponentStatus(
    string Name,
    string Label,
    StartupState State,
    int Failures,
    string Detail,
    string LastError,
    DateTimeOffset? ReadySince,
    IReadOnlyList<string> DependsOn,
    bool Optional)
{
    public bool IsReady => State == StartupState.Ready;
    /// <summary>Start-up has finished with this component one way or the other (ready, degraded or not configured).</summary>
    public bool IsSettled => State is StartupState.Ready or StartupState.Degraded or StartupState.NotConfigured;
}

/// <summary>
/// Guardian's start-up orchestration. Each dependency (the database, the voice, Halo, the Worker) is registered with a
/// probe and the components it depends on. A component isn't tried until its dependencies are ready; a failed attempt
/// is retried with bounded backoff; once the fast budget is spent it is marked degraded (Guardian carries on without it)
/// and is still retried slowly, so it recovers without restarting the application. A component that was ready can be
/// reported lost by whoever uses it, and is then retried the same way. Dependent work waits with
/// <see cref="WaitSettledAsync"/> or <see cref="WaitReadyAsync"/> instead of a fixed delay.
/// Probes and <see cref="Changed"/> run on the context that registered the component (the UI thread in the desktop).
/// </summary>
public sealed class StartupReadiness : IDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Component> _components = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly TimeProvider _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private TaskCompletionSource _anyChange = NewSignal();

    public StartupReadiness(TimeProvider? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _clock = clock ?? TimeProvider.System;
        _delay = delay ?? ((wait, token) => Task.Delay(wait, token));
    }

    /// <summary>Raised whenever a component's state, detail or failure count changes.</summary>
    public event Action<StartupComponentStatus>? Changed;

    /// <summary>Registers a component and starts trying it at once (after its dependencies are ready).</summary>
    /// <param name="probe">Brings the component up, or checks it is up; returns a short detail. Throws when it isn't.</param>
    public void Register(string name, string label, Func<CancellationToken, Task<string>> probe,
        StartupRetryPolicy? policy = null, IReadOnlyList<string>? dependsOn = null, bool optional = false)
    {
        var component = Add(name, label, policy ?? StartupRetryPolicy.Default, dependsOn ?? [], optional, probe);
        _ = RunAsync(component);
    }

    /// <summary>Registers a component that isn't set up on this PC, so nothing waits for it.</summary>
    public void RegisterNotConfigured(string name, string label, string detail)
    {
        var component = Add(name, label, StartupRetryPolicy.Default, [], optional: true, probe: null);
        Set(component, StartupState.NotConfigured, detail);
    }

    public bool IsRegistered(string name) { lock (_sync) return _components.ContainsKey(name); }

    public bool IsReady(string name) => Status(name)?.IsReady ?? false;

    public StartupComponentStatus? Status(string name)
    {
        lock (_sync) return _components.TryGetValue(name, out var c) ? Snapshot(c) : null;
    }

    public IReadOnlyList<StartupComponentStatus> Snapshot()
    {
        lock (_sync) return _order.Select(n => Snapshot(_components[n])).ToList();
    }

    /// <summary>Waits until the component is ready, up to the timeout. False if it isn't (yet).</summary>
    public async Task<bool> WaitReadyAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var state = await WaitUntilAsync(name, s => s.IsReady, timeout, cancellationToken);
        return state?.IsReady ?? false;
    }

    /// <summary>Waits until the component has settled (ready, degraded or not configured), up to the timeout. Returns its
    /// status then, or the status at the timeout; null for an unknown component.</summary>
    public Task<StartupComponentStatus?> WaitSettledAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        WaitUntilAsync(name, s => s.IsSettled, timeout, cancellationToken);

    /// <summary>Waits for the component's first answer: ready, or its first failure (or settled), up to the timeout.</summary>
    public Task<StartupComponentStatus?> WaitFirstResultAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        WaitUntilAsync(name, s => s.IsSettled || s.Failures > 0, timeout, cancellationToken);

    /// <summary>Waits until every registered component has settled, up to the timeout.</summary>
    public async Task<IReadOnlyList<StartupComponentStatus>> WaitAllSettledAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        limit.CancelAfter(timeout);
        while (true)
        {
            Task change;
            lock (_sync)
            {
                if (_order.All(n => Snapshot(_components[n]).IsSettled)) break;
                change = _anyChange.Task;
            }
            try { await change.WaitAsync(limit.Token); }
            catch (OperationCanceledException) { break; }
        }
        return Snapshot();
    }

    /// <summary>Skips the current backoff wait and tries the component now (degraded or retrying components only).</summary>
    public void RetryNow(string name)
    {
        TaskCompletionSource? wake;
        lock (_sync)
        {
            if (!_components.TryGetValue(name, out var c) || c.Probe is null) return;
            wake = c.Wake;
        }
        wake.TrySetResult();
    }

    /// <summary>Retries every component that isn't ready now.</summary>
    public void RetryAllNow()
    {
        foreach (var status in Snapshot().Where(s => s.State is StartupState.Retrying or StartupState.Degraded)) RetryNow(status.Name);
    }

    /// <summary>A component that was ready has stopped working (a failed call by whoever uses it): mark it retrying and
    /// bring it back with the usual backoff. Ignored unless the component is ready.</summary>
    public void ReportLost(string name, string error)
    {
        TaskCompletionSource? lost;
        lock (_sync)
        {
            if (!_components.TryGetValue(name, out var c) || c.Probe is null || c.State != StartupState.Ready) return;
            c.Ready = NewSignal();
            c.Failures = 1;
            c.LastError = Trim(error);
            lost = c.Lost;
            c.Lost = NewSignal();
        }
        lost.TrySetResult();
    }

    /// <summary>One line for the status bar, e.g. "Database ready · Voice loading · Halo retrying (attempt 3)".</summary>
    public string Summary()
    {
        var parts = Snapshot().Select(s => s.State switch
        {
            StartupState.Ready => $"{s.Label} ready",
            StartupState.Starting => $"{s.Label} starting",
            StartupState.Waiting => $"{s.Label} {s.Detail}",
            StartupState.Retrying => $"{s.Label} retrying (attempt {s.Failures + 1})",
            StartupState.Degraded => $"{s.Label} unavailable, retrying",
            StartupState.NotConfigured => $"{s.Label} not set up",
            _ => s.Label,
        });
        return string.Join(" · ", parts);
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _stop.Dispose();
    }

    // ---------------------------------------------------------------------------------------------

    private sealed class Component(string name, string label, StartupRetryPolicy policy, IReadOnlyList<string> dependsOn, bool optional,
        Func<CancellationToken, Task<string>>? probe)
    {
        public string Name { get; } = name;
        public string Label { get; } = label;
        public StartupRetryPolicy Policy { get; } = policy;
        public IReadOnlyList<string> DependsOn { get; } = dependsOn;
        public bool Optional { get; } = optional;
        public Func<CancellationToken, Task<string>>? Probe { get; } = probe;
        public StartupState State { get; set; } = StartupState.Waiting;
        public int Failures { get; set; }
        public string Detail { get; set; } = "waiting";
        public string LastError { get; set; } = "";
        public DateTimeOffset? ReadySince { get; set; }
        public TaskCompletionSource Ready { get; set; } = NewSignal();
        public TaskCompletionSource Lost { get; set; } = NewSignal();
        public TaskCompletionSource Wake { get; set; } = NewSignal();
        public TaskCompletionSource Changed { get; set; } = NewSignal();
    }

    private Component Add(string name, string label, StartupRetryPolicy policy, IReadOnlyList<string> dependsOn, bool optional,
        Func<CancellationToken, Task<string>>? probe)
    {
        var component = new Component(name, label, policy, dependsOn, optional, probe);
        lock (_sync)
        {
            if (_components.ContainsKey(name)) throw new InvalidOperationException($"Start-up component '{name}' is already registered.");
            foreach (var dependency in dependsOn)
                if (!_components.ContainsKey(dependency))
                    throw new InvalidOperationException($"Start-up component '{name}' depends on '{dependency}', which isn't registered yet.");
            _components[name] = component;
            _order.Add(name);
        }
        return component;
    }

    private async Task RunAsync(Component c)
    {
        var stop = _stop.Token;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await WaitForDependenciesAsync(c, stop);

                Set(c, c.Failures == 0 ? StartupState.Starting : c.State == StartupState.Degraded ? StartupState.Degraded : StartupState.Retrying,
                    c.Failures == 0 ? "starting" : $"attempt {c.Failures + 1}");
                string detail;
                try
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    attempt.CancelAfter(c.Policy.AttemptTimeout);
                    try { detail = await c.Probe!(attempt.Token).WaitAsync(attempt.Token); }
                    catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                    {
                        throw new TimeoutException($"No answer within {c.Policy.AttemptTimeout.TotalSeconds:0} seconds.");
                    }
                }
                catch (Exception ex) when (!stop.IsCancellationRequested)
                {
                    int failures;
                    TaskCompletionSource wake;
                    lock (_sync)
                    {
                        c.Failures++;
                        c.LastError = Trim(ex.GetBaseException().Message);
                        failures = c.Failures;
                        c.Wake = NewSignal();
                        wake = c.Wake;
                    }
                    var wait = c.Policy.DelayAfter(failures);
                    Set(c, failures >= c.Policy.FastAttempts ? StartupState.Degraded : StartupState.Retrying,
                        $"next attempt in {Describe(wait)}");
                    await Task.WhenAny(_delay(wait, stop), wake.Task);
                    continue;
                }

                TaskCompletionSource lost;
                lock (_sync)
                {
                    c.Failures = 0;
                    c.LastError = "";
                    c.ReadySince = _clock.GetUtcNow();
                    lost = c.Lost;
                }
                Set(c, StartupState.Ready, string.IsNullOrWhiteSpace(detail) ? "ready" : detail);
                // Stay ready until someone reports it lost; then go round again.
                await lost.Task.WaitAsync(stop);
                Set(c, StartupState.Retrying, "lost; reconnecting");
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task WaitForDependenciesAsync(Component c, CancellationToken stop)
    {
        while (true)
        {
            Component? blocking;
            Task ready, change;
            lock (_sync)
            {
                blocking = c.DependsOn.Select(n => _components[n]).FirstOrDefault(d => d.State != StartupState.Ready);
                if (blocking is null) return;
                ready = blocking.Ready.Task;
                change = blocking.Changed.Task;
            }
            // A dependency that's degraded or not set up holds this one in degraded too (it can't work), until it recovers.
            var held = blocking.State is StartupState.Degraded or StartupState.NotConfigured;
            Set(c, held ? StartupState.Degraded : StartupState.Waiting, $"waiting for {blocking.Label.ToLowerInvariant()}");
            await Task.WhenAny(ready, change).WaitAsync(stop);
        }
    }

    private void Set(Component c, StartupState state, string detail)
    {
        StartupComponentStatus snapshot;
        TaskCompletionSource changed, any;
        TaskCompletionSource? ready = null;
        lock (_sync)
        {
            if (c.State == state && c.Detail == detail) return;
            c.State = state;
            c.Detail = detail;
            if (state == StartupState.Ready) ready = c.Ready;
            else c.ReadySince = null;
            snapshot = Snapshot(c);
            changed = c.Changed;
            c.Changed = NewSignal();
            any = _anyChange;
            _anyChange = NewSignal();
        }
        ready?.TrySetResult();
        changed.TrySetResult();
        any.TrySetResult();
        try { Changed?.Invoke(snapshot); }
        catch { /* a listener's fault must not stop start-up */ }
    }

    private async Task<StartupComponentStatus?> WaitUntilAsync(string name, Func<StartupComponentStatus, bool> done, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        limit.CancelAfter(timeout);
        while (true)
        {
            Task change;
            lock (_sync)
            {
                if (!_components.TryGetValue(name, out var c)) return null;
                var status = Snapshot(c);
                if (done(status)) return status;
                change = c.Changed.Task;
            }
            try { await change.WaitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Status(name);
            }
        }
    }

    private static StartupComponentStatus Snapshot(Component c) =>
        new(c.Name, c.Label, c.State, c.Failures, c.Detail, c.LastError, c.ReadySince, c.DependsOn, c.Optional);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static string Trim(string value)
    {
        var text = (value ?? "").ReplaceLineEndings(" ").Trim();
        return text.Length <= 240 ? text : text[..240] + "…";
    }

    private static string Describe(TimeSpan wait) =>
        wait >= TimeSpan.FromMinutes(1) ? $"{wait.TotalMinutes:0.#} min" : $"{Math.Max(1, wait.TotalSeconds):0} s";
}

/// <summary>Pure checks used by the start-up probes, kept here so they're tested.</summary>
public static class StartupProbes
{
    /// <summary>How long the Worker may go without reporting before it counts as not running.</summary>
    public static readonly TimeSpan WorkerQuietLimit = TimeSpan.FromMinutes(30);

    /// <summary>The Worker is up when it has reported health, and recently. Throws (with the reason) when it isn't.</summary>
    public static string DescribeWorkerHealth(IReadOnlyCollection<DateTimeOffset> lastReports, DateTimeOffset now)
    {
        if (lastReports.Count == 0) throw new InvalidOperationException("The Worker hasn't reported any health yet.");
        var newest = lastReports.Max();
        var quiet = now - newest;
        if (quiet > WorkerQuietLimit)
            throw new InvalidOperationException(
                $"The Worker hasn't reported for {(quiet.TotalHours >= 1 ? $"{quiet.TotalHours:0.#} hours" : $"{quiet.TotalMinutes:0} minutes")}; the service may be stopped.");
        return $"{lastReports.Count} components reporting, latest {newest.ToLocalTime():HH:mm}";
    }

    /// <summary>A connection failure worth retrying (network, timeout, a transient database error), as opposed to a bug.</summary>
    public static bool IsTransientConnectionFailure(Exception error)
    {
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            if (e is TimeoutException or System.Net.Sockets.SocketException or System.Net.Http.HttpRequestException or System.IO.IOException)
                return true;
            if (e is System.Data.Common.DbException { IsTransient: true }) return true;
            if (e is OperationCanceledException) return true;
        }
        return false;
    }
}
