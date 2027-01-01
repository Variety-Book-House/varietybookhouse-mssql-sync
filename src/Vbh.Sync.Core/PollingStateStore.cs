using System;
using System.IO;

namespace Vbh.Sync.Core;

public enum StateLoadStatus
{
    /// <summary>The file was read fine.</summary>
    Loaded,
    /// <summary>No state file (first run, or it was deleted): there is no baseline.</summary>
    Missing,
    /// <summary>The main file was damaged or gone; the previous save (.bak) was used. A few products may be sent again.</summary>
    RestoredFromBackup,
    /// <summary>The file (and its .bak) cannot be read: there is no baseline and nothing is sent until one is recorded.</summary>
    Corrupt,
}

public sealed class PollingStateLoad
{
    public PollingStateLoad(PollingState state, StateLoadStatus status, string? message)
    {
        State = state;
        Status = status;
        Message = message;
    }

    /// <summary>Always usable; empty (no baseline) for Missing and Corrupt.</summary>
    public PollingState State { get; }
    public StateLoadStatus Status { get; }
    public string? Message { get; }
}

public sealed class StateLockedException : Exception
{
    public StateLockedException(string message) : base(message) { }
}

/// <summary>Where the polling state lives (the local file in production, memory in tests).</summary>
public interface IPollingStateStore
{
    /// <summary>For logs and messages (a path). Never a secret.</summary>
    string Location { get; }

    /// <summary>Reads the state. Never throws for a missing or damaged file, and never writes.</summary>
    PollingStateLoad Load();

    /// <summary>Atomically replaces the stored state. Clears <see cref="PollingState.Dirty"/>.</summary>
    void Save(PollingState state);

    /// <summary>Makes this process the only writer (service vs. console commands). Throws <see cref="StateLockedException"/>.</summary>
    IDisposable AcquireLock();
}

/// <summary>
/// The state in one local file. Saves are atomic: write "file.tmp", flush it to disk, then File.Replace it over the
/// target, which keeps the previous version as "file.bak". A crash leaves either the old or the new file, never half of one.
/// </summary>
public sealed class FilePollingStateStore : IPollingStateStore
{
    private readonly string _path;
    private bool _mainWasDamaged;

    public FilePollingStateStore(string path)
    {
        _path = Path.GetFullPath(path);
    }

    public string Location => _path;
    private string Bak => _path + ".bak";
    private string Tmp => _path + ".tmp";

    public PollingStateLoad Load()
    {
        _mainWasDamaged = false;
        var mainExists = File.Exists(_path);
        string? mainProblem = null;
        if (mainExists)
        {
            try
            {
                return new PollingStateLoad(PollingStateFormat.Deserialize(File.ReadAllBytes(_path)), StateLoadStatus.Loaded, null);
            }
            catch (StateCorruptException ex)
            {
                mainProblem = ex.Message;
            }
            catch (IOException ex)
            {
                mainProblem = "it could not be read (" + ex.GetType().Name + ")";
            }
            catch (UnauthorizedAccessException)
            {
                mainProblem = "it could not be read (access denied)";
            }
            _mainWasDamaged = true;
        }

        if (File.Exists(Bak))
        {
            try
            {
                var state = PollingStateFormat.Deserialize(File.ReadAllBytes(Bak));
                return new PollingStateLoad(state, StateLoadStatus.RestoredFromBackup,
                    (mainExists ? "The state file " + _path + " is damaged (" + mainProblem + ")" : "The state file " + _path + " is missing")
                    + "; the previous save (" + Bak + ") was used instead. A few products may be sent again.");
            }
            catch (Exception ex) when (ex is StateCorruptException || ex is IOException || ex is UnauthorizedAccessException)
            {
                return Damaged(mainExists ? mainProblem : "missing", ex is StateCorruptException ? ex.Message : ex.GetType().Name);
            }
        }

        if (mainExists) return Damaged(mainProblem, "no backup file");
        return new PollingStateLoad(new PollingState(), StateLoadStatus.Missing, "There is no state file at " + _path + ".");
    }

    private PollingStateLoad Damaged(string? mainProblem, string bakProblem) =>
        new PollingStateLoad(new PollingState(), StateLoadStatus.Corrupt,
            "The state file " + _path + " cannot be used (" + mainProblem + "; backup: " + bakProblem + "). Nothing will be sent until a baseline or catchup is recorded. "
            + "The damaged file is kept next to it as .corrupt.");

    public void Save(PollingState state)
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var bytes = PollingStateFormat.Serialize(state);
        using (var fs = new FileStream(Tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(true);   // to the disk, not only the OS cache
        }

        if (_mainWasDamaged && File.Exists(_path))
        {
            // Keep the evidence, and keep the good .bak: File.Replace would copy the damaged file over it.
            var corrupt = _path + ".corrupt";
            if (File.Exists(corrupt)) File.Delete(corrupt);
            File.Move(_path, corrupt);
        }
        _mainWasDamaged = false;

        if (File.Exists(_path)) File.Replace(Tmp, _path, Bak);
        else File.Move(Tmp, _path);
        state.Dirty = false;
    }

    public IDisposable AcquireLock()
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var lockPath = _path + ".lock";
        try
        {
            var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            return fs;
        }
        catch (IOException)
        {
            throw new StateLockedException("Another VbhSync process is using the state file " + _path
                + " (is the service running? Stop it with 'sc stop VbhProductSync' or run this from the service itself).");
        }
    }
}
