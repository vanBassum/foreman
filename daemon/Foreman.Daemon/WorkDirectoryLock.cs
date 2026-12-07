namespace Foreman.Daemon;

/// <summary>
/// One worker per work directory: two in the same folder would take each
/// other's sessions, worktrees and token. Held by keeping ".foreman/worker.lock"
/// open without sharing for as long as the worker runs; the system lets go of
/// it when the process ends, however it ends.
/// </summary>
public sealed class WorkDirectoryLock : IDisposable
{
    private readonly FileStream _file;

    private WorkDirectoryLock(FileStream file) => _file = file;

    /// <summary>The lock, or null when another worker holds it.</summary>
    public static WorkDirectoryLock? TryAcquire(string stateDirectory)
    {
        Directory.CreateDirectory(stateDirectory);
        try
        {
            // FileShare.None is a real lock on Windows, and flock() elsewhere: two workers exclude each other everywhere.
            return new(new FileStream(Path.Combine(stateDirectory, "worker.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void Dispose() => _file.Dispose();
}
