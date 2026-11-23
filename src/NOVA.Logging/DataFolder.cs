namespace NOVA.Logging;

/// <summary>
/// The user data folder (%LOCALAPPDATA%\YOURINADVB: channels, settings, keys, Plugins, Csa with FFDecsa.dll, logs).
/// The program was called MouadDVB before: on the first start of the new name the old folder is moved over in one
/// step, so nothing is lost. When it cannot be moved (a file in it is open, no right) the old folder keeps being used,
/// the same way by the interface and by the engine, so they always agree.
/// </summary>
public static class DataFolder
{
    public const string Name = "YOURINADVB";
    public const string OldName = "MouadDVB";
    private static string? _path;
    private static readonly object Gate = new();

    public static string Path { get { lock (Gate) return _path ??= Resolve(); } }

    /// <summary>What happened on the first call ("" when nothing was moved), for the log.</summary>
    public static string Note { get; private set; } = "";

    private static string Resolve()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string now = System.IO.Path.Combine(root, Name), old = System.IO.Path.Combine(root, OldName);
        if (Directory.Exists(now) || !Directory.Exists(old)) return now;
        try
        {
            Directory.Move(old, now);
            Note = $"User data moved from {old} to {now}";
            return now;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Note = $"User data stays in {old} (could not move it: {ex.Message})";
            return old;
        }
    }
}
