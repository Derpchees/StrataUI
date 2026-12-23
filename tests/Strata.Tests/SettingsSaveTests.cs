using System.IO;
using Strata.Shell.Services;
using Xunit;

namespace Strata.Tests;

/// <summary>Sola: cambia la configuración compartida, que otras pruebas también leen.</summary>
[CollectionDefinition(nameof(SettingsSaveTests), DisableParallelization = true)]
public class SettingsSaveCollection;

[Collection(nameof(SettingsSaveTests))]
public sealed class SettingsSaveTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("strata-settings-").FullName;
    private readonly bool _suppressed = Settings.SuppressSave;
    private readonly (FilesSortKey, bool) _sort = (Settings.Current.FilesSort, Settings.Current.FilesSortDescending);

    private string FilePath => Path.Combine(_folder, "settings.json");

    public SettingsSaveTests()
    {
        Settings.SavePath = FilePath;
        Settings.SuppressSave = false;
    }

    public void Dispose()
    {
        (Settings.Current.FilesSort, Settings.Current.FilesSortDescending) = _sort;
        Settings.SuppressSave = _suppressed;
        Settings.SavePath = null;
        Directory.Delete(_folder, true);
    }

    [Fact]
    public void Update_changes_saves_and_then_notifies()
    {
        bool savedBeforeNotice = false;
        FilesSortKey seen = default;
        void OnChanged()
        {
            seen = Settings.Current.FilesSort;
            savedBeforeNotice = File.Exists(FilePath);
        }
        Settings.Changed += OnChanged;
        try
        {
            Settings.Update(s => (s.FilesSort, s.FilesSortDescending) = (FilesSortKey.Size, true));
        }
        finally
        {
            Settings.Changed -= OnChanged;
        }

        Assert.Equal(FilesSortKey.Size, seen);
        Assert.True(savedBeforeNotice);
        var read = Settings.Deserialize(File.ReadAllText(FilePath));
        Assert.Equal(FilesSortKey.Size, read.FilesSort);
        Assert.True(read.FilesSortDescending);
    }

    [Fact]
    public void Save_does_not_notify_and_keeps_the_previous_file_as_backup()
    {
        int notices = 0;
        void OnChanged() => notices++;
        Settings.Changed += OnChanged;
        try
        {
            Settings.Current.FilesSort = FilesSortKey.Type;
            Settings.Save();
            Settings.Current.FilesSort = FilesSortKey.Modified;
            Settings.Save();
        }
        finally
        {
            Settings.Changed -= OnChanged;
        }

        Assert.Equal(0, notices);
        Assert.Equal(FilesSortKey.Modified, Settings.Deserialize(File.ReadAllText(FilePath)).FilesSort);
        Assert.Equal(FilesSortKey.Type, Settings.Deserialize(File.ReadAllText(SafeFile.BackupOf(FilePath))).FilesSort);
    }

    [Fact]
    public void A_file_that_cannot_be_written_does_not_stop_the_change()
    {
        Settings.SavePath = Path.Combine(FilePath, "settings.json"); // FilePath será un archivo, no una carpeta
        File.WriteAllText(FilePath, "");
        bool noticed = false;
        void OnChanged() => noticed = true;
        Settings.Changed += OnChanged;
        try
        {
            Settings.Update(s => s.FilesSort = FilesSortKey.Size);
        }
        finally
        {
            Settings.Changed -= OnChanged;
        }
        Assert.True(noticed);
        Assert.Equal(FilesSortKey.Size, Settings.Current.FilesSort);
    }
}
