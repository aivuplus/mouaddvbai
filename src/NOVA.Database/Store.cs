using Microsoft.Data.Sqlite;

namespace NOVA.Database;

/// <summary>
/// Local SQLite storage. The file stays in the user's profile, so updates keep it. Copies go to a "backups"
/// folder next to it: before a schema upgrade, once a day, and before a restore. A restore copies a backup
/// into the open database with SQLite's backup API, so the file itself is never deleted or replaced.
/// </summary>
public sealed class Store : IDisposable
{
    private const int SchemaVersion = 1;
    private const int KeepBackups = 10;
    private readonly SqliteConnection _db;
    private readonly object _gate = new();

    public string FilePath { get; }
    public string BackupDir { get; }

    public Store(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        FilePath = Path.GetFullPath(path);
        BackupDir = Path.Combine(Path.GetDirectoryName(FilePath)!, "backups");
        _db = new SqliteConnection($"Data Source={path}");
        _db.Open();
        Exec("PRAGMA journal_mode=WAL;");
        Exec("CREATE TABLE IF NOT EXISTS kv (key TEXT PRIMARY KEY, value TEXT NOT NULL, updated TEXT NOT NULL);");
        Migrate();
    }

    private void Migrate()
    {
        int current = int.TryParse(Get("schema_version"), out var v) ? v : 0;
        if (current > 0 && current < SchemaVersion) Backup($"before-schema-{SchemaVersion}");
        if (current < SchemaVersion) Set("schema_version", SchemaVersion.ToString());
    }

    /// <summary>Copies the database to the backups folder and keeps the newest ten copies. Returns the copy's path.</summary>
    public string Backup(string reason)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(BackupDir);
            var safe = new string(reason.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').ToArray());
            var file = Path.Combine(BackupDir, $"nova-{DateTime.Now:yyyyMMdd-HHmmss}-{safe}.db");
            for (int i = 2; File.Exists(file); i++) file = Path.Combine(BackupDir, $"nova-{DateTime.Now:yyyyMMdd-HHmmss}-{safe}-{i}.db");
            using (var dest = new SqliteConnection($"Data Source={file};Pooling=False"))
            {
                dest.Open();
                _db.BackupDatabase(dest);
            }
            foreach (var old in Backups().Skip(KeepBackups))
                try { old.Delete(); } catch (IOException) { /* removed next time */ }
            return file;
        }
    }

    /// <summary>One copy per day: made when the newest copy is from an earlier day. Returns the new copy or null.</summary>
    public string? DailyBackup()
    {
        var newest = Backups().FirstOrDefault();
        return newest != null && newest.LastWriteTime.Date == DateTime.Now.Date ? null : Backup("daily");
    }

    /// <summary>The copies in the backups folder, newest first.</summary>
    public IReadOnlyList<FileInfo> Backups() =>
        Directory.Exists(BackupDir) ? new DirectoryInfo(BackupDir).GetFiles("nova-*.db").OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name).ToList() : [];

    /// <summary>
    /// Puts the contents of a copy from the backups folder back into the open database. The current contents
    /// are copied first ("before-restore"). Only files in the backups folder that hold this app's table are accepted.
    /// </summary>
    public void RestoreFrom(string fileName)
    {
        lock (_gate)
        {
            var file = Path.GetFullPath(Path.Combine(BackupDir, Path.GetFileName(fileName)));
            if (!file.StartsWith(Path.GetFullPath(BackupDir), StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
                throw new FileNotFoundException("Backup not found", fileName);
            using var src = new SqliteConnection($"Data Source={file};Mode=ReadOnly;Pooling=False");
            src.Open();
            using (var c = src.CreateCommand())
            {
                c.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='kv'";
                if (Convert.ToInt32(c.ExecuteScalar()) != 1) throw new InvalidDataException("Not a YOURINADVB database");
            }
            DropPending();
            Backup("before-restore");
            src.BackupDatabase(_db);
        }
    }

    public string? Get(string key)
    {
        lock (_pendingGate) if (_pending.TryGetValue(key, out var waiting)) return waiting;
        lock (_gate)
        {
            if (_disposed) return null;
            using var c = _db.CreateCommand();
            c.CommandText = "SELECT value FROM kv WHERE key=$k";
            c.Parameters.AddWithValue("$k", key);
            return c.ExecuteScalar() as string;
        }
    }

    // ---------- writes in the background ----------
    private readonly object _pendingGate = new();
    private readonly Dictionary<string, string> _pending = [];
    private Task _writer = Task.CompletedTask;

    /// <summary>
    /// Saves a value on a background thread, so a large value (the channel list, the guide) never blocks the
    /// interface. Writes of the same key that pile up are merged: only the newest value is written.
    /// <see cref="Get"/> returns the waiting value at once; <see cref="Flush"/> and <see cref="Dispose"/> wait for it.
    /// </summary>
    public void SetLater(string key, string value)
    {
        lock (_pendingGate)
        {
            if (_disposed) return;
            bool idle = _pending.Count == 0;
            _pending[key] = value;
            if (idle) _writer = _writer.ContinueWith(_ => WritePending(), TaskScheduler.Default);
        }
    }

    private void WritePending()
    {
        while (true)
        {
            KeyValuePair<string, string>[] batch;
            int epoch;
            lock (_pendingGate)
            {
                if (_pending.Count == 0) return;
                batch = [.. _pending];
                epoch = _epoch;
            }
            foreach (var (k, v) in batch)
            {
                try
                {
                    lock (_gate)
                    {
                        // after a restore (DropPending) values taken before it are not written
                        if (_disposed || _db.State != System.Data.ConnectionState.Open) return;
                        if (epoch != Volatile.Read(ref _epoch)) break;
                        SetLocked(k, v);
                    }
                }
                catch (SqliteException ex) { System.Diagnostics.Trace.WriteLine($"Store write {k}: {ex.Message}"); }
            }
            lock (_pendingGate)
            {
                // a value that changed again while it was written stays for the next round
                foreach (var (k, v) in batch)
                    if (_pending.TryGetValue(k, out var now) && ReferenceEquals(now, v)) _pending.Remove(k);
            }
        }
    }

    /// <summary>Waits until every value given to <see cref="SetLater"/> is written.</summary>
    public void Flush()
    {
        Task w;
        lock (_pendingGate) w = _writer;
        try { w.Wait(TimeSpan.FromSeconds(10)); } catch (AggregateException) { }
        WritePending();
    }

    /// <summary>Forgets values not yet written (a restore must not be overwritten by the old state).</summary>
    public void DropPending()
    {
        lock (_pendingGate) { _pending.Clear(); Interlocked.Increment(ref _epoch); }
    }

    private int _epoch;

    public void Set(string key, string value)
    {
        // late UI messages can arrive during shutdown, after the connection is disposed - ignore them
        if (_disposed || _db.State != System.Data.ConnectionState.Open) return;
        lock (_gate) SetLocked(key, value);
    }

    private void SetLocked(string key, string value)
    {
        using var c = _db.CreateCommand();
        c.CommandText = "INSERT INTO kv(key,value,updated) VALUES($k,$v,$t) ON CONFLICT(key) DO UPDATE SET value=$v, updated=$t";
        c.Parameters.AddWithValue("$k", key);
        c.Parameters.AddWithValue("$v", value);
        c.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("O"));
        c.ExecuteNonQuery();
    }

    private void Exec(string sql)
    {
        using var c = _db.CreateCommand();
        c.CommandText = sql;
        c.ExecuteNonQuery();
    }

    private bool _disposed;
    public void Dispose()
    {
        if (_disposed) return;
        try { Flush(); } catch (Exception ex) when (ex is SqliteException or InvalidOperationException) { }
        lock (_gate) { _disposed = true; _db.Dispose(); }
    }
}
