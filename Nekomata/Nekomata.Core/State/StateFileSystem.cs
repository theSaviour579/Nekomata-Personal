namespace Nekomata.Core.State;

/// <summary>
/// The file operations the state primitive needs, behind an interface so tests can inject faults (a failed flush, a
/// failed replace, a locked file) without touching real state.
/// </summary>
public interface IStateFileSystem
{
    bool FileExists(string path);
    byte[] ReadAllBytes(string path);
    /// <summary>Creates a new file (fails if it exists), writes the bytes and flushes them to disk.</summary>
    void WriteNewFileDurably(string path, byte[] bytes);
    /// <summary>Replaces <paramref name="destination"/> with <paramref name="source"/> (same directory).</summary>
    void Replace(string source, string destination);
    /// <summary>Moves <paramref name="source"/> to a destination that doesn't exist yet.</summary>
    void MoveNew(string source, string destination);
    void Copy(string source, string destination);
    void Delete(string path);
    void CreateDirectory(string path);
    IEnumerable<string> EnumerateFiles(string directory, string pattern);
}

public sealed class PhysicalStateFileSystem : IStateFileSystem
{
    public static readonly PhysicalStateFileSystem Instance = new();

    public bool FileExists(string path) => File.Exists(path);

    public byte[] ReadAllBytes(string path)
    {
        // Share read and delete: an atomic replace by another process doesn't fail this read; we see old or new bytes.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    public void WriteNewFileDurably(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    public void Replace(string source, string destination) => File.Replace(source, destination, null, ignoreMetadataErrors: true);

    public void MoveNew(string source, string destination) => File.Move(source, destination, overwrite: false);

    public void Copy(string source, string destination) => File.Copy(source, destination, overwrite: false);

    public void Delete(string path) => File.Delete(path);

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public IEnumerable<string> EnumerateFiles(string directory, string pattern) =>
        Directory.Exists(directory) ? Directory.EnumerateFiles(directory, pattern) : [];
}
