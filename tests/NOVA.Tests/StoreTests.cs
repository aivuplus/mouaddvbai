using NOVA.Database;
using Xunit;

namespace NOVA.Tests;

/// <summary>Runs on a database in a temporary folder; the user's own database is never opened.</summary>
public sealed class StoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mouaddvb-store-" + Guid.NewGuid().ToString("N"));

    private Store Open() => new(Path.Combine(_dir, "nova.db"));

    [Fact]
    public void Values_survive_closing_and_opening()
    {
        using (var s = Open()) s.Set("app_state", "{\"v\":1}");
        using var again = Open();
        Assert.Equal("{\"v\":1}", again.Get("app_state"));
        Assert.Equal("1", again.Get("schema_version"));
    }

    [Fact]
    public void Backup_and_restore_bring_the_old_contents_back()
    {
        using var s = Open();
        s.Set("app_state", "before");
        var copy = s.Backup("test");
        Assert.True(File.Exists(copy));
        s.Set("app_state", "after");
        s.RestoreFrom(Path.GetFileName(copy));
        Assert.Equal("before", s.Get("app_state"));
        // the contents before the restore were copied first
        Assert.Contains(s.Backups(), f => f.Name.Contains("before-restore"));
        Assert.True(File.Exists(s.FilePath));
    }

    [Fact]
    public void Only_ten_backups_are_kept()
    {
        using var s = Open();
        for (int i = 0; i < 13; i++) s.Backup("n" + i);
        Assert.Equal(10, s.Backups().Count);
    }

    [Fact]
    public void Daily_backup_is_made_once_a_day()
    {
        using var s = Open();
        Assert.NotNull(s.DailyBackup());
        Assert.Null(s.DailyBackup());
    }

    [Fact]
    public void Restore_refuses_files_outside_the_backups_folder_and_foreign_files()
    {
        using var s = Open();
        Assert.Throws<FileNotFoundException>(() => s.RestoreFrom("..\\nova.db-missing"));
        Directory.CreateDirectory(s.BackupDir);
        var foreign = Path.Combine(s.BackupDir, "nova-foreign.db");
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={foreign};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE other(x)";
            cmd.ExecuteNonQuery();
        }
        s.Set("app_state", "mine");
        Assert.Throws<InvalidDataException>(() => s.RestoreFrom("nova-foreign.db"));
        Assert.Equal("mine", s.Get("app_state"));
    }

    [Fact]
    public void Background_writes_are_readable_at_once_and_saved_on_close()
    {
        using (var s = Open())
        {
            for (int i = 0; i < 50; i++) s.SetLater("app_state", "v" + i);
            Assert.Equal("v49", s.Get("app_state"));        // the newest value, before it reached the disk
        }
        using var again = Open();
        Assert.Equal("v49", again.Get("app_state"));         // Dispose waited for the writer
    }

    [Fact]
    public void Restore_drops_background_writes_of_the_old_state()
    {
        using var s = Open();
        s.Set("app_state", "good");
        var copy = Path.GetFileName(s.Backup("test"));
        s.SetLater("app_state", "old page");
        s.RestoreFrom(copy);
        s.Flush();
        Assert.Equal("good", s.Get("app_state"));
    }

    [Fact]
    public void Writes_after_dispose_are_ignored()
    {
        var s = Open();
        s.Dispose();
        s.Set("late", "x");          // must not throw (late interface messages at shutdown)
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }
}
