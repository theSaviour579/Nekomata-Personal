namespace Nekomata.Core.State.Ledgers;

public enum MarkerResult { Created, AlreadyExists, Failed }

/// <summary>
/// Once-per-period marker files (<c>morning-briefing-yyyy-MM-dd.done</c> and the like, A1.2). Their meaning is unchanged:
/// a marker's existence says the period's job has been done (or claimed). What changes is how they are created:
/// <see cref="TryCreate"/> writes the content to a temporary file, flushes it and moves it into place only if no marker
/// exists yet. So an interrupted write never leaves a half-written marker, and when two desktop processes race for the
/// same period exactly one of them creates it (the other gets <see cref="MarkerResult.AlreadyExists"/>). Nothing here
/// deletes or expires markers.
/// </summary>
public static class MarkerFiles
{
    public static bool Exists(string path, IStateFileSystem? fileSystem = null) => (fileSystem ?? PhysicalStateFileSystem.Instance).FileExists(path);

    public static MarkerResult TryCreate(string path, string content, IStateFileSystem? fileSystem = null)
    {
        var fs = fileSystem ?? PhysicalStateFileSystem.Instance;
        var full = Path.GetFullPath(path);
        if (fs.FileExists(full)) return MarkerResult.AlreadyExists;
        var directory = Path.GetDirectoryName(full)!;
        var temporary = Path.Combine(directory, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        try
        {
            fs.CreateDirectory(directory);
            fs.WriteNewFileDurably(temporary, System.Text.Encoding.UTF8.GetBytes(content ?? ""));
            try
            {
                fs.MoveNew(temporary, full); // fails if the marker appeared meanwhile: the other creator wins
                return MarkerResult.Created;
            }
            catch (IOException) when (fs.FileExists(full))
            {
                return MarkerResult.AlreadyExists;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Marker {Path.GetFileName(full)} not created ({ex.GetType().Name}).");
            return MarkerResult.Failed;
        }
        finally
        {
            try { if (fs.FileExists(temporary)) fs.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
