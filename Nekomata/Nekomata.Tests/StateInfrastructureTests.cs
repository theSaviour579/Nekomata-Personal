using System.Text;
using System.Text.Json;
using Nekomata.Core.State;
using Xunit;

namespace Nekomata.Tests;

/// <summary>A1.1: the shared JSON state primitive. Every test works in its own temporary folder, never on live state.</summary>
public sealed class StateInfrastructureTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "nekomata-state-tests", Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_folder, "prefs.json");

    public StateInfrastructureTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static JsonStateOptions<List<string>> ListOptions(int schema = 1, int bare = 1, bool envelope = false,
        Func<JsonElement, int, List<string>?>? upgrade = null) => new()
    {
        SchemaVersion = schema, BareFormatVersion = bare, WriteEnvelope = envelope, Upgrade = upgrade,
        Validate = v => v.Any(x => x is null) ? "An entry is null." : null
    };

    private JsonDocumentFile<List<string>> Doc(IStateFailureSink? sink = null, IStateFileSystem? fs = null, JsonStateOptions<List<string>>? options = null) =>
        new("test.prefs", FilePath, options ?? ListOptions(), sink, fs);

    private void WriteRaw(string text) => File.WriteAllText(FilePath, text);
    private byte[] RawBytes() => File.ReadAllBytes(FilePath);

    [Fact]
    public void A_missing_file_is_missing_not_a_failure_and_can_be_created()
    {
        var sink = new RecordingSink();
        var doc = Doc(sink);
        var read = doc.Read(TestContext.Current.CancellationToken);
        Assert.Equal(StateReadStatus.Missing, read.Status);
        Assert.True(read.IsUsable);
        Assert.Empty(sink.Reports);
        Assert.True(doc.Write(["b", "a"], TestContext.Current.CancellationToken).Succeeded);
        Assert.Equal("""["b","a"]""", File.ReadAllText(FilePath));
    }

    [Fact]
    public void A_bare_legacy_file_loads_as_the_bare_format_version()
    {
        WriteRaw("""["Email","Teams"]""");
        var read = Doc().Read(TestContext.Current.CancellationToken);
        Assert.Equal(StateReadStatus.Loaded, read.Status);
        Assert.Equal(1, read.Version);
        Assert.Equal(new[] { "Email", "Teams" }, read.Value!);
    }

    [Fact]
    public void A_versioned_file_loads_and_an_older_one_is_upgraded()
    {
        var options = ListOptions(schema: 2, bare: 1, envelope: true,
            upgrade: (payload, version) => version == 1 ? payload.Deserialize<List<string>>()!.Select(s => s.ToUpperInvariant()).ToList() : null);
        WriteRaw("""{"nekomataStateVersion":2,"data":["x"]}""");
        var current = Doc(options: options).Read(TestContext.Current.CancellationToken);
        Assert.Equal((StateReadStatus.Loaded, 2), (current.Status, current.Version));
        Assert.Equal(new[] { "x" }, current.Value!);

        WriteRaw("""["old"]""");
        var upgraded = Doc(options: options).Read(TestContext.Current.CancellationToken);
        Assert.Equal((StateReadStatus.Loaded, 1), (upgraded.Status, upgraded.Version));
        Assert.Equal(new[] { "OLD" }, upgraded.Value!);

        Assert.True(Doc(options: options).Write(["y"], TestContext.Current.CancellationToken).Succeeded);
        Assert.Equal("""{"nekomataStateVersion":2,"data":["y"]}""", File.ReadAllText(FilePath));
    }

    [Fact]
    public void A_newer_version_is_refused_and_protected_from_overwrite()
    {
        const string newer = """{"nekomataStateVersion":99,"data":{"whatever":true}}""";
        WriteRaw(newer);
        var sink = new RecordingSink();
        var doc = Doc(sink);
        var read = doc.Read(TestContext.Current.CancellationToken);
        Assert.Equal(StateReadStatus.UnsupportedVersion, read.Status);
        Assert.False(read.IsUsable);
        var write = doc.Write(["new"], TestContext.Current.CancellationToken);
        Assert.Equal(StateWriteStatus.Blocked, write.Status);
        Assert.Equal(newer, File.ReadAllText(FilePath));
        Assert.Contains(sink.Reports, f => f.Kind == StateFailureKind.UnsupportedVersion);
    }

    [Theory]
    [InlineData("""["a",""")]
    [InlineData("not json")]
    [InlineData("")]
    public void Invalid_json_is_corrupt_quarantined_and_left_in_place(string text)
    {
        WriteRaw(text);
        var before = RawBytes();
        var sink = new RecordingSink();
        var read = Doc(sink).Read(TestContext.Current.CancellationToken);
        Assert.Equal(StateReadStatus.Corrupt, read.Status);
        Assert.Null(read.Value);
        Assert.Equal(before, RawBytes());
        var copy = Assert.Single(Directory.GetFiles(Path.Combine(_folder, JsonDocumentFile<List<string>>.QuarantineFolderName)));
        Assert.Equal(before, File.ReadAllBytes(copy));
        Assert.Equal(Path.GetFileName(copy), Assert.Single(sink.Reports).QuarantineCopy);
    }

    [Theory]
    [InlineData("""{"a":1}""")]
    [InlineData("""[1,2]""")]
    [InlineData("""[null]""")]
    [InlineData("""null""")]
    [InlineData("""{"nekomataStateVersion":"one","data":[]}""")]
    [InlineData("""{"nekomataStateVersion":1}""")]
    public void Valid_json_with_invalid_domain_data_is_invalid_and_kept(string text)
    {
        WriteRaw(text);
        var doc = Doc();
        Assert.Equal(StateReadStatus.Invalid, doc.Read(TestContext.Current.CancellationToken).Status);
        Assert.Equal(StateWriteStatus.Blocked, doc.Write(["x"], TestContext.Current.CancellationToken).Status);
        Assert.Equal(text, File.ReadAllText(FilePath));
    }

    [Fact]
    public void A_save_after_a_failed_read_never_replaces_the_file_with_defaults_even_from_another_instance()
    {
        WriteRaw("""["kept",""");
        var first = Doc();
        Assert.Equal(StateReadStatus.Corrupt, first.Read(TestContext.Current.CancellationToken).Status);
        Assert.Equal(StateWriteStatus.Blocked, first.Write([], TestContext.Current.CancellationToken).Status);
        // A second instance that never read the file is protected the same way.
        Assert.Equal(StateWriteStatus.Blocked, Doc().Write([], TestContext.Current.CancellationToken).Status);
        Assert.Equal("""["kept",""", File.ReadAllText(FilePath));
    }

    [Fact]
    public void Invalid_values_are_refused_before_anything_is_written()
    {
        WriteRaw("""["good"]""");
        var write = Doc().Write(["ok", null!], TestContext.Current.CancellationToken);
        Assert.Equal(StateWriteStatus.RejectedInvalid, write.Status);
        Assert.Equal("""["good"]""", File.ReadAllText(FilePath));
    }

    [Fact]
    public void A_failed_replace_leaves_the_previous_file_and_no_temporary_file()
    {
        WriteRaw("""["previous"]""");
        var sink = new RecordingSink();
        var fs = new FaultyFileSystem { FailReplace = true };
        var write = Doc(sink, fs).Write(["next"], TestContext.Current.CancellationToken);
        Assert.Equal(StateWriteStatus.Failed, write.Status);
        Assert.Equal("""["previous"]""", File.ReadAllText(FilePath));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
        Assert.Contains(sink.Reports, f => f.Kind == StateFailureKind.WriteFailed);
    }

    [Fact]
    public void An_interrupted_write_before_the_replace_leaves_the_previous_file()
    {
        WriteRaw("""["previous"]""");
        var fs = new FaultyFileSystem { FailWriteAfterBytes = 3 };
        Assert.Equal(StateWriteStatus.Failed, Doc(fs: fs).Write(["next", "longer"], TestContext.Current.CancellationToken).Status);
        Assert.Equal("""["previous"]""", File.ReadAllText(FilePath));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
        // Then a normal write replaces the whole file in one step.
        Assert.True(Doc().Write(["next"], TestContext.Current.CancellationToken).Succeeded);
        Assert.Equal("""["next"]""", File.ReadAllText(FilePath));
    }

    [Fact]
    public void The_write_uses_a_temporary_file_in_the_same_directory_and_replaces_the_target()
    {
        WriteRaw("""["previous"]""");
        var fs = new FaultyFileSystem();
        Assert.True(Doc(fs: fs).Write(["next"], TestContext.Current.CancellationToken).Succeeded);
        var temp = Assert.Single(fs.Written);
        Assert.Equal(_folder, Path.GetDirectoryName(temp));
        Assert.EndsWith(".tmp", temp, StringComparison.Ordinal);
        Assert.Equal((temp, Path.GetFullPath(FilePath)), Assert.Single(fs.Replaced));
    }

    [Fact]
    public async Task Concurrent_reads_and_writes_from_several_instances_never_see_a_partial_file()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.True(Doc().Write(["0"], ct).Succeeded);
        var values = Enumerable.Range(1, 40).Select(i => new List<string> { i.ToString(), new string('x', i * 50) }).ToList();
        var bad = 0;
        var tasks = values.Select(v => Task.Run(() =>
        {
            var writer = Doc();
            if (!writer.Write(v, ct).Succeeded) Interlocked.Increment(ref bad);
            var reader = Doc();
            if (reader.Read(ct).Status != StateReadStatus.Loaded) Interlocked.Increment(ref bad);
        }, ct)).ToList();
        await Task.WhenAll(tasks);
        Assert.Equal(0, bad);
        var final = Doc().Read(ct);
        Assert.Equal(StateReadStatus.Loaded, final.Status);
        Assert.Contains(values, v => v.SequenceEqual(final.Value!));
    }

    [Fact]
    public void A_cancelled_operation_does_nothing()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Equal(StateReadStatus.Cancelled, Doc().Read(cts.Token).Status);
        Assert.Equal(StateWriteStatus.Cancelled, Doc().Write(["x"], cts.Token).Status);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void An_unreadable_file_is_inaccessible_not_missing_and_blocks_saves()
    {
        WriteRaw("""["kept"]""");
        var fs = new FaultyFileSystem { FailRead = true };
        var sink = new RecordingSink();
        var read = Doc(sink, fs).Read(TestContext.Current.CancellationToken);
        Assert.Equal(StateReadStatus.Inaccessible, read.Status);
        Assert.Equal(StateWriteStatus.Blocked, Doc(sink, fs).Write(["x"], TestContext.Current.CancellationToken).Status);
        Assert.Equal("""["kept"]""", File.ReadAllText(FilePath));
        Assert.Contains(sink.Reports, f => f.Kind == StateFailureKind.Inaccessible);
    }

    [Fact]
    public void The_same_bad_content_is_quarantined_once_and_a_changed_file_again()
    {
        WriteRaw("""["one",""");
        var doc = Doc();
        doc.Read(TestContext.Current.CancellationToken);
        doc.Read(TestContext.Current.CancellationToken);
        var quarantine = Path.Combine(_folder, JsonDocumentFile<List<string>>.QuarantineFolderName);
        Assert.Single(Directory.GetFiles(quarantine));
        WriteRaw("""["two",""");
        doc.Read(TestContext.Current.CancellationToken);
        Assert.Equal(2, Directory.GetFiles(quarantine).Length);
    }

    [Fact]
    public void The_explicit_recovery_replaces_an_unreadable_file_only_after_it_is_quarantined()
    {
        WriteRaw("""["broken",""");
        var doc = Doc();
        Assert.Equal(StateWriteStatus.Blocked, doc.Write(["fresh"], TestContext.Current.CancellationToken).Status);
        Assert.True(doc.ReplaceUnreadable(["fresh"], TestContext.Current.CancellationToken).Succeeded);
        Assert.Equal("""["fresh"]""", File.ReadAllText(FilePath));
        var copy = Assert.Single(Directory.GetFiles(Path.Combine(_folder, JsonDocumentFile<List<string>>.QuarantineFolderName)));
        Assert.Equal("""["broken",""", File.ReadAllText(copy));
    }

    [Fact]
    public void Failures_carry_no_file_contents()
    {
        const string secretish = """{"note":"SECRET-VALUE-123","items":[1""";
        WriteRaw(secretish);
        var sink = new RecordingSink();
        Doc(sink).Read(TestContext.Current.CancellationToken);
        var failure = Assert.Single(sink.Reports);
        Assert.DoesNotContain("SECRET-VALUE-123", failure.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET-VALUE-123", failure.QuarantineCopy, StringComparison.Ordinal);
        Assert.Equal("prefs.json", failure.FileName);
        Assert.Equal(16, failure.ContentHash.Length);
    }

    [Fact]
    public void The_health_monitor_reports_each_distinct_failure_once_until_the_state_is_healthy_again()
    {
        var notified = new List<StateFailure>();
        var recovered = new List<string>();
        var monitor = new StateHealthMonitor(notified.Add, recovered.Add);
        WriteRaw("""["bad",""");
        var doc = Doc(monitor);
        for (var i = 0; i < 5; i++) { doc.Read(TestContext.Current.CancellationToken); doc.Write(["x"], TestContext.Current.CancellationToken); }
        Assert.Equal(2, notified.Count); // the corrupt file, and the refused save for that same file
        Assert.Single(monitor.OpenFailures, f => f.Kind == StateFailureKind.Corrupt);

        WriteRaw("""["good"]""");
        Assert.True(doc.Read(TestContext.Current.CancellationToken).IsLoaded);
        Assert.Equal(new[] { "test.prefs" }, recovered);
        Assert.Empty(monitor.OpenFailures);

        WriteRaw("""["bad again",""");
        doc.Read(TestContext.Current.CancellationToken);
        Assert.Equal(3, notified.Count);
    }

    [Fact]
    public void A_notification_that_reads_the_failing_state_again_does_not_recurse()
    {
        WriteRaw("""["bad",""");
        var calls = 0;
        JsonDocumentFile<List<string>>? doc = null;
        var monitor = new StateHealthMonitor(_ => { calls++; doc!.Read(TestContext.Current.CancellationToken); doc.Write(["x"], TestContext.Current.CancellationToken); });
        doc = Doc(monitor);
        doc.Read(TestContext.Current.CancellationToken);
        Assert.Equal(1, calls);
        Assert.Equal(1, monitor.NotificationsSent);
    }

    private sealed class RecordingSink : IStateFailureSink
    {
        public List<StateFailure> Reports { get; } = [];
        public void Report(StateFailure failure) { lock (Reports) Reports.Add(failure); }
        public void MarkHealthy(string stateId) { }
    }

    /// <summary>The real file system with switchable faults.</summary>
    private sealed class FaultyFileSystem : IStateFileSystem
    {
        private readonly PhysicalStateFileSystem _real = PhysicalStateFileSystem.Instance;
        public bool FailRead { get; init; }
        public bool FailReplace { get; init; }
        public int? FailWriteAfterBytes { get; init; }
        public List<string> Written { get; } = [];
        public List<(string, string)> Replaced { get; } = [];

        public bool FileExists(string path) => _real.FileExists(path);
        public byte[] ReadAllBytes(string path) => FailRead ? throw new UnauthorizedAccessException("injected") : _real.ReadAllBytes(path);
        public void WriteNewFileDurably(string path, byte[] bytes)
        {
            if (path.EndsWith(".tmp", StringComparison.Ordinal)) Written.Add(path);
            if (FailWriteAfterBytes is { } n && path.EndsWith(".tmp", StringComparison.Ordinal))
            {
                File.WriteAllBytes(path, bytes.Take(n).ToArray()); // a torn temporary file
                throw new IOException("injected: disk full");
            }
            _real.WriteNewFileDurably(path, bytes);
        }
        public void Replace(string source, string destination)
        {
            if (FailReplace) throw new IOException("injected: replace failed");
            Replaced.Add((source, destination));
            _real.Replace(source, destination);
        }
        public void MoveNew(string source, string destination) => _real.MoveNew(source, destination);
        public void Copy(string source, string destination) => _real.Copy(source, destination);
        public void Delete(string path) => _real.Delete(path);
        public void CreateDirectory(string path) => _real.CreateDirectory(path);
        public IEnumerable<string> EnumerateFiles(string directory, string pattern) => _real.EnumerateFiles(directory, pattern);
    }
}
