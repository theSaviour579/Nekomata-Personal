using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace Nekomata.Core.State;

/// <summary>One lock object per full path, shared by every JsonDocumentFile instance in this process whatever its type.</summary>
internal static class StateFileLocks
{
    private static readonly ConcurrentDictionary<string, object> Locks = new(StringComparer.OrdinalIgnoreCase);
    public static object For(string fullPath) => Locks.GetOrAdd(fullPath, _ => new object());
}

public enum StateReadStatus { Loaded, Missing, Corrupt, Invalid, UnsupportedVersion, Inaccessible, Cancelled }

public enum StateWriteStatus { Written, RejectedInvalid, Blocked, Failed, Cancelled }

/// <summary>The outcome of a read. <see cref="Missing"/> (no file yet) is a normal state; every other non-<c>Loaded</c>
/// status means existing state could not be used and must not be overwritten by an ordinary save.</summary>
public sealed record StateReadResult<T>(StateReadStatus Status, T? Value, int Version, StateFailure? Failure) where T : class
{
    public bool IsLoaded => Status == StateReadStatus.Loaded;
    public bool IsMissing => Status == StateReadStatus.Missing;
    /// <summary>True when the caller may use the value (or its own default for a missing file) and save later.</summary>
    public bool IsUsable => Status is StateReadStatus.Loaded or StateReadStatus.Missing;
}

public sealed record StateWriteResult(StateWriteStatus Status, StateFailure? Failure)
{
    public bool Succeeded => Status == StateWriteStatus.Written;
}

/// <summary>The outcome of an atomic read-modify-write (A1.2).</summary>
public enum StateUpdateStatus
{
    /// <summary>The mutation was applied and committed.</summary>
    Written,
    /// <summary>The mutation asked for no change; nothing was written. <see cref="StateUpdateResult{T}.Value"/> is the latest committed value.</summary>
    Unchanged,
    /// <summary>The existing file can't be read safely; nothing was written and the mutation was not run.</summary>
    Blocked,
    /// <summary>The mutated value failed validation; nothing was written.</summary>
    RejectedInvalid,
    /// <summary>Writing failed; the previous file is unchanged.</summary>
    Failed,
    /// <summary>Another process held the file for longer than the timeout; nothing was read or written. Try again later.</summary>
    Busy,
    Cancelled
}

/// <summary>
/// <paramref name="ReadStatus"/> is how the latest committed state was found (<see cref="StateReadStatus.Missing"/> when
/// there was no file). <paramref name="Value"/> is the committed value after the update (null when there is none).
/// </summary>
public sealed record StateUpdateResult<T>(StateUpdateStatus Status, StateReadStatus ReadStatus, T? Value, StateFailure? Failure) where T : class
{
    public bool Succeeded => Status is StateUpdateStatus.Written or StateUpdateStatus.Unchanged;
}

/// <summary>Format and validation rules for one JSON state file.</summary>
public sealed class JsonStateOptions<T> where T : class
{
    /// <summary>The newest format version this build reads and writes.</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>The version a file without an envelope (the pre-A1 bare JSON format) is treated as.</summary>
    public int BareFormatVersion { get; init; } = 1;

    /// <summary>
    /// False keeps writing the bare format (so an older build, a restore or the web still read it unchanged). True writes
    /// <c>{"nekomataStateVersion": n, "data": ...}</c>. Reading accepts both.
    /// </summary>
    public bool WriteEnvelope { get; init; }

    public JsonSerializerOptions Serializer { get; init; } = new();

    /// <summary>Domain validation; returns a short reason (never the data) when the value isn't acceptable.</summary>
    public Func<T, string?> Validate { get; init; } = _ => null;

    /// <summary>Converts an older version's payload to the current shape. Without it, only the current version loads.</summary>
    public Func<JsonElement, int, T?>? Upgrade { get; init; }
}

/// <summary>
/// One typed JSON state file. Reads distinguish a missing file from a failed read. A file that is corrupt, invalid, from
/// a newer version or unreadable is never overwritten by an ordinary save: it is copied to quarantine (once per distinct
/// content), reported once, and saves are refused until it is fixed or deliberately replaced with
/// <see cref="ReplaceUnreadable"/>. Writes validate first, write a temporary file in the same directory, flush it to
/// disk and then replace the target in one step, so a failed or interrupted save leaves the previous file as it was.
/// Reads and writes of the same path are serialised within this process, across every instance.
/// </summary>
/// <remarks>
/// Guarantees and limits: the replace is atomic on NTFS and other journalling file systems on the same volume (readers
/// see the old or the new file, never a mix); WriteThrough plus Flush(true) ask the OS to put the bytes on disk before the
/// replace, but power loss between the flush and the replace's metadata update can still leave the old file. Since A1.2
/// every read-for-write, write and <see cref="Update"/> also holds a per-file named mutex, so two desktop processes are
/// serialised too; <see cref="Update"/> holds both locks across reading the latest file, validating it, mutating and
/// committing, so concurrent additions can't overwrite one another. <see cref="Write"/> still replaces the whole value
/// (last writer wins) and is meant for state with a single writer.
/// </remarks>
public sealed class JsonDocumentFile<T> where T : class
{
    public const string EnvelopeVersionProperty = "nekomataStateVersion";
    public const string EnvelopeDataProperty = "data";
    public const string QuarantineFolderName = "state-quarantine";

    private readonly IStateFileSystem _fs;
    private readonly IStateFailureSink _sink;
    private readonly TimeProvider _clock;
    private readonly object _lock;

    public JsonDocumentFile(string stateId, string path, JsonStateOptions<T> options, IStateFailureSink? sink = null,
        IStateFileSystem? fileSystem = null, TimeProvider? clock = null)
    {
        if (string.IsNullOrWhiteSpace(stateId)) throw new ArgumentException("A state identifier is required.", nameof(stateId));
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A path is required.", nameof(path));
        StateId = stateId;
        Path = System.IO.Path.GetFullPath(path);
        Options = options ?? throw new ArgumentNullException(nameof(options));
        if (Options.SchemaVersion < 1 || Options.BareFormatVersion < 1 || Options.BareFormatVersion > Options.SchemaVersion)
            throw new ArgumentException("Schema versions must be 1 or higher, and the bare format can't be newer than the schema.", nameof(options));
        _sink = sink ?? NullStateFailureSink.Instance;
        _fs = fileSystem ?? PhysicalStateFileSystem.Instance;
        _clock = clock ?? TimeProvider.System;
        _lock = StateFileLocks.For(Path);
    }

    public string StateId { get; }
    public string Path { get; }
    public JsonStateOptions<T> Options { get; }
    public string FileName => System.IO.Path.GetFileName(Path);
    public string QuarantineFolder => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, QuarantineFolderName);

    public StateReadResult<T> Read(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return new(StateReadStatus.Cancelled, null, 0, null);
        lock (_lock)
        {
            var result = ReadCore(cancellationToken, report: true);
            if (result.IsUsable) _sink.MarkHealthy(StateId);
            return result;
        }
    }

    public Task<StateReadResult<T>> ReadAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Read(cancellationToken), cancellationToken);

    /// <summary>
    /// Saves <paramref name="value"/>. Refused (nothing written) when the value fails validation, or when the file on disk
    /// can't be read safely right now - whichever instance read it last.
    /// </summary>
    public StateWriteResult Write(T value, CancellationToken cancellationToken = default) => WriteCore(value, allowReplacingUnreadable: false, cancellationToken);

    public Task<StateWriteResult> WriteAsync(T value, CancellationToken cancellationToken = default) =>
        Task.Run(() => Write(value, cancellationToken), cancellationToken);

    /// <summary>
    /// Atomic read-modify-write (A1.2). Under the per-process lock and the cross-process mutex: reads the latest committed
    /// file, refuses (<see cref="StateUpdateStatus.Blocked"/>, reported) if it can't be read safely, otherwise runs
    /// <paramref name="mutate"/> on it (null when the file doesn't exist yet), validates the result and commits it with
    /// the same temporary-file-and-replace as <see cref="Write"/>. <paramref name="mutate"/> returns null for "no change".
    /// It runs while the locks are held, so it must be quick and must not touch other state files.
    /// </summary>
    public StateUpdateResult<T> Update(Func<T?, T?> mutate, CancellationToken cancellationToken = default, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        if (cancellationToken.IsCancellationRequested) return new(StateUpdateStatus.Cancelled, StateReadStatus.Cancelled, null, null);
        lock (_lock)
        {
            using var crossProcess = StateProcessLock.Acquire(Path, timeout ?? StateProcessLock.DefaultTimeout);
            if (!crossProcess.Acquired) return new(StateUpdateStatus.Busy, StateReadStatus.Cancelled, null, null);
            var exists = _fs.FileExists(Path);
            var current = exists ? ReadCore(cancellationToken, report: true) : new StateReadResult<T>(StateReadStatus.Missing, null, 0, null);
            if (current.Status == StateReadStatus.Cancelled) return new(StateUpdateStatus.Cancelled, current.Status, null, null);
            if (current.Status == StateReadStatus.Missing) exists = false;
            if (!current.IsUsable)
            {
                var blocked = Failure(StateFailureKind.WriteBlocked,
                    $"Not saved: the existing file is {Describe(current.Status)} and is kept as it is until it's recovered.",
                    current.Failure?.ContentHash ?? "", current.Failure?.QuarantineCopy ?? "");
                _sink.Report(blocked);
                return new(StateUpdateStatus.Blocked, current.Status, null, blocked);
            }
            if (current.IsLoaded) _sink.MarkHealthy(StateId);

            var next = mutate(current.Value);
            if (next is null) return new(StateUpdateStatus.Unchanged, current.Status, current.Value, null);
            if (cancellationToken.IsCancellationRequested) return new(StateUpdateStatus.Cancelled, current.Status, current.Value, null);

            var prepared = Prepare(next);
            if (prepared.Failure is not null) return new(StateUpdateStatus.RejectedInvalid, current.Status, current.Value, prepared.Failure);
            var committed = Commit(prepared.Bytes!, exists, cancellationToken);
            return committed.Status switch
            {
                StateWriteStatus.Written => new(StateUpdateStatus.Written, current.Status, next, null),
                StateWriteStatus.Cancelled => new(StateUpdateStatus.Cancelled, current.Status, current.Value, null),
                _ => new(StateUpdateStatus.Failed, current.Status, current.Value, committed.Failure)
            };
        }
    }

    /// <summary>
    /// The explicit recovery path: replaces an unreadable file with <paramref name="value"/>, but only after its exact
    /// current contents are safely in quarantine. Use when the user has chosen to start again rather than repair the file.
    /// </summary>
    public StateWriteResult ReplaceUnreadable(T value, CancellationToken cancellationToken = default) => WriteCore(value, allowReplacingUnreadable: true, cancellationToken);

    private StateWriteResult WriteCore(T value, bool allowReplacingUnreadable, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (cancellationToken.IsCancellationRequested) return new(StateWriteStatus.Cancelled, null);
        var prepared = Prepare(value);
        if (prepared.Failure is not null) return new(StateWriteStatus.RejectedInvalid, prepared.Failure);

        lock (_lock)
        {
            using var crossProcess = StateProcessLock.Acquire(Path, StateProcessLock.DefaultTimeout);
            if (!crossProcess.Acquired)
            {
                var busy = Failure(StateFailureKind.WriteFailed, "Not saved: another Nekomata process kept the file busy; the previous file was left unchanged.", "");
                _sink.Report(busy);
                return new(StateWriteStatus.Failed, busy);
            }
            if (cancellationToken.IsCancellationRequested) return new(StateWriteStatus.Cancelled, null);
            var exists = _fs.FileExists(Path);
            if (exists)
            {
                var current = ReadCore(cancellationToken, report: true);
                if (current.Status == StateReadStatus.Cancelled) return new(StateWriteStatus.Cancelled, null);
                if (current.Status == StateReadStatus.Missing) exists = false;
                else if (!current.IsUsable)
                {
                    var hash = current.Failure?.ContentHash ?? "";
                    var quarantined = current.Failure?.QuarantineCopy.Length > 0;
                    if (!allowReplacingUnreadable || !quarantined || current.Status == StateReadStatus.Inaccessible)
                    {
                        var blocked = Failure(StateFailureKind.WriteBlocked,
                            $"Not saved: the existing file is {Describe(current.Status)} and is kept as it is until it's recovered.", hash, current.Failure?.QuarantineCopy ?? "");
                        _sink.Report(blocked);
                        return new(StateWriteStatus.Blocked, blocked);
                    }
                }
            }
            return Commit(prepared.Bytes!, exists, cancellationToken);
        }
    }

    /// <summary>Validates and serialises a value, and checks that the bytes read back through the same pipeline.</summary>
    private (byte[]? Bytes, StateFailure? Failure) Prepare(T value)
    {
        var invalid = SafeValidate(value);
        if (invalid is not null) return (null, Failure(StateFailureKind.Invalid, $"Refused to save: {invalid}", ""));
        try
        {
            var bytes = Serialize(value);
            // What we write must read back: same pipeline, same validation.
            var check = Interpret(bytes);
            if (check.Status != StateReadStatus.Loaded)
                return (null, Failure(StateFailureKind.Invalid, "Refused to save: the serialised value doesn't read back.", ""));
            return (bytes, null);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return (null, Failure(StateFailureKind.Invalid, $"Refused to save: couldn't serialise ({ex.GetType().Name}).", ""));
        }
    }

    /// <summary>Temporary file in the same directory, flushed, then replaced (or moved into place). Caller holds both locks.</summary>
    private StateWriteResult Commit(byte[] bytes, bool exists, CancellationToken cancellationToken)
    {
        var directory = System.IO.Path.GetDirectoryName(Path)!;
        var temporary = System.IO.Path.Combine(directory, $".{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            _fs.CreateDirectory(directory);
            _fs.WriteNewFileDurably(temporary, bytes);
            if (cancellationToken.IsCancellationRequested) { TryDelete(temporary); return new(StateWriteStatus.Cancelled, null); }
            if (exists) _fs.Replace(temporary, Path);
            else _fs.MoveNew(temporary, Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        {
            TryDelete(temporary);
            var failed = Failure(StateFailureKind.WriteFailed, $"Not saved ({ex.GetType().Name}); the previous file was left unchanged.", "");
            _sink.Report(failed);
            return new(StateWriteStatus.Failed, failed);
        }
        _sink.MarkHealthy(StateId);
        return new(StateWriteStatus.Written, null);
    }

    private StateReadResult<T> ReadCore(CancellationToken cancellationToken, bool report)
    {
        if (!_fs.FileExists(Path)) return new(StateReadStatus.Missing, null, 0, null);
        byte[] bytes;
        try { bytes = ReadWithRetry(cancellationToken); }
        catch (OperationCanceledException) { return new(StateReadStatus.Cancelled, null, 0, null); }
        catch (FileNotFoundException) { return new(StateReadStatus.Missing, null, 0, null); }
        catch (DirectoryNotFoundException) { return new(StateReadStatus.Missing, null, 0, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            var failure = Failure(StateFailureKind.Inaccessible, $"Couldn't read the file ({ex.GetType().Name}).", "");
            if (report) _sink.Report(failure);
            return new(StateReadStatus.Inaccessible, null, 0, failure);
        }

        var interpreted = Interpret(bytes);
        if (interpreted.Status == StateReadStatus.Loaded) return interpreted;

        var hash = Hash(bytes);
        var copy = Quarantine(bytes, hash);
        var kind = interpreted.Status switch
        {
            StateReadStatus.Corrupt => StateFailureKind.Corrupt,
            StateReadStatus.UnsupportedVersion => StateFailureKind.UnsupportedVersion,
            _ => StateFailureKind.Invalid
        };
        var reported = Failure(kind, interpreted.Failure?.Reason ?? Describe(interpreted.Status), hash, copy);
        if (report) _sink.Report(reported);
        return interpreted with { Value = null, Failure = reported };
    }

    private byte[] ReadWithRetry(CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return _fs.ReadAllBytes(Path); }
            catch (IOException ex) when (attempt < 3 && ex is not FileNotFoundException and not DirectoryNotFoundException)
            {
                Thread.Sleep(40 * attempt); // a sharing violation during another process's replace is momentary
            }
        }
    }

    /// <summary>Bytes to a typed value: envelope or bare format, version check, upgrade, domain validation.</summary>
    private StateReadResult<T> Interpret(byte[] bytes)
    {
        // Tolerate a UTF-8 byte order mark (an editor may add one); everything else must be exact JSON.
        var span = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? bytes.AsMemory(3) : bytes.AsMemory();
        JsonDocument document;
        try { document = JsonDocument.Parse(span, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow }); }
        catch (JsonException ex) { return new(StateReadStatus.Corrupt, null, 0, Failure(StateFailureKind.Corrupt, $"Not valid JSON (line {ex.LineNumber + 1}, position {ex.BytePositionInLine + 1}).", "")); }
        using (document)
        {
            var root = document.RootElement;
            int version;
            JsonElement payload;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(EnvelopeVersionProperty, out var v))
            {
                if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out version) || version < 1)
                    return new(StateReadStatus.Invalid, null, 0, Failure(StateFailureKind.Invalid, "The format version isn't a positive whole number.", ""));
                if (!root.TryGetProperty(EnvelopeDataProperty, out payload))
                    return new(StateReadStatus.Invalid, null, version, Failure(StateFailureKind.Invalid, "The versioned file has no data.", ""));
            }
            else
            {
                version = Options.BareFormatVersion;
                payload = root;
            }
            if (version > Options.SchemaVersion)
                return new(StateReadStatus.UnsupportedVersion, null, version,
                    Failure(StateFailureKind.UnsupportedVersion, $"Written by a newer version (format {version}; this build reads up to {Options.SchemaVersion}).", ""));

            T? value;
            try
            {
                value = version == Options.SchemaVersion ? payload.Deserialize<T>(Options.Serializer)
                    : Options.Upgrade is { } upgrade ? upgrade(payload, version) : null;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
            {
                return new(StateReadStatus.Invalid, null, version, Failure(StateFailureKind.Invalid, $"Not the expected shape ({ex.GetType().Name}).", ""));
            }
            if (value is null)
                return new(StateReadStatus.Invalid, null, version,
                    Failure(StateFailureKind.Invalid, version == Options.SchemaVersion ? "The file holds no value." : $"Format {version} can't be upgraded by this build.", ""));
            var invalid = SafeValidate(value);
            if (invalid is not null) return new(StateReadStatus.Invalid, null, version, Failure(StateFailureKind.Invalid, invalid, ""));
            return new(StateReadStatus.Loaded, value, version, null);
        }
    }

    private byte[] Serialize(T value)
    {
        if (!Options.WriteEnvelope) return JsonSerializer.SerializeToUtf8Bytes(value, Options.Serializer);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber(EnvelopeVersionProperty, Options.SchemaVersion);
            writer.WritePropertyName(EnvelopeDataProperty);
            JsonSerializer.Serialize(writer, value, Options.Serializer);
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    /// <summary>Copies unreadable bytes to the quarantine folder once per distinct content. Never moves or edits the original.</summary>
    private string Quarantine(byte[] bytes, string hash)
    {
        try
        {
            var folder = QuarantineFolder;
            var existing = _fs.EnumerateFiles(folder, $"{FileName}.*.{hash}.unreadable").FirstOrDefault();
            if (existing is not null) return System.IO.Path.GetFileName(existing);
            _fs.CreateDirectory(folder);
            var name = $"{FileName}.{_clock.GetUtcNow():yyyyMMddTHHmmssfffZ}.{hash}.unreadable";
            var target = System.IO.Path.Combine(folder, name);
            // Written from the bytes already read, so the copy is exactly what failed even if the file changes meanwhile.
            _fs.WriteNewFileDurably(target, bytes);
            return name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            System.Diagnostics.Debug.WriteLine($"State quarantine copy for {StateId} failed ({ex.GetType().Name}); the original file is untouched.");
            return "";
        }
    }

    private string? SafeValidate(T value)
    {
        try { return Options.Validate(value); }
        catch (Exception ex) { return $"Validation failed ({ex.GetType().Name})."; }
    }

    private void TryDelete(string path)
    {
        try { if (_fs.FileExists(path)) _fs.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private StateFailure Failure(StateFailureKind kind, string reason, string hash, string quarantine = "") =>
        new(StateId, FileName, kind, reason, hash, quarantine, _clock.GetUtcNow());

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes))[..16].ToLowerInvariant();

    private static string Describe(StateReadStatus status) => status switch
    {
        StateReadStatus.Corrupt => "not valid JSON",
        StateReadStatus.Invalid => "not in the expected shape",
        StateReadStatus.UnsupportedVersion => "from a newer version",
        StateReadStatus.Inaccessible => "unreadable",
        _ => status.ToString()
    };
}
