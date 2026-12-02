using System;
using System.Collections.Generic;
using System.IO;
using Stellar.PhotoStudio;
using Xunit;

namespace Stellar.PhotoStudio.Tests;

// The one-time move of motions / poses out of plugindata\photostudio into the framework data folder (DataFolders.cs).
// Real temp folders through RealFileOps (Directory.Move / File.Move), plus a throwing fake for the "keep going" rule.
public sealed class DataFolderMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ps-move-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _info = new(), _warn = new();
    private string Old => Path.Combine(_root, "plugindata", "photostudio");
    private string NewData => Path.Combine(_root, "plugindata", "stellar.photostudio.data");

    public DataFolderMigrationTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private string Touch(string path, string text = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private DataFolderMigration.Result[] Run(IFileOps? fs = null) => DataFolderMigration.Run(Old,
        new[] { ("motions", Path.Combine(NewData, "motions")), ("poses", Path.Combine(NewData, "poses")) },
        fs ?? RealFileOps.Instance, _info.Add, _warn.Add);

    [Fact]
    public void Songs_loose_files_and_poses_move_and_the_old_folders_go()
    {
        Touch(Path.Combine(Old, "motions", "Babel", "song.json"), "{\"files\":{}}");
        Touch(Path.Combine(Old, "motions", "Babel", "lip", "a.vmd"));
        Touch(Path.Combine(Old, "motions", "loose.vmd"));
        Touch(Path.Combine(Old, "poses", "1.vpd"));
        Touch(Path.Combine(Old, "poses", "Group", "2.vmd"));

        var r = Run();

        Assert.Equal(new DataFolderMigration.Result(2, 0, 0), r[0]);
        Assert.Equal(new DataFolderMigration.Result(2, 0, 0), r[1]);
        Assert.Equal("{\"files\":{}}", File.ReadAllText(Path.Combine(NewData, "motions", "Babel", "song.json")));
        Assert.True(File.Exists(Path.Combine(NewData, "motions", "Babel", "lip", "a.vmd")));
        Assert.True(File.Exists(Path.Combine(NewData, "motions", "loose.vmd")));
        Assert.True(File.Exists(Path.Combine(NewData, "poses", "1.vpd")));
        Assert.True(File.Exists(Path.Combine(NewData, "poses", "Group", "2.vmd")));
        Assert.False(Directory.Exists(Old));   // emptied → the old parent goes too
        Assert.Contains(_info, l => l.StartsWith("[PhotoStudio] data folder move: motions 2 moved, 0 skipped (exists) → "));
        Assert.Empty(_warn);
    }

    [Fact]
    public void A_name_the_new_folder_already_has_is_skipped_not_overwritten()
    {
        Touch(Path.Combine(Old, "motions", "Babel", "song.json"), "old");
        Touch(Path.Combine(Old, "motions", "Other", "a.vmd"));
        Touch(Path.Combine(NewData, "motions", "Babel", "song.json"), "new");

        var r = Run();

        Assert.Equal(new DataFolderMigration.Result(1, 1, 0), r[0]);
        Assert.Equal("new", File.ReadAllText(Path.Combine(NewData, "motions", "Babel", "song.json")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(Old, "motions", "Babel", "song.json")));   // left in place
        Assert.True(File.Exists(Path.Combine(NewData, "motions", "Other", "a.vmd")));
        Assert.True(Directory.Exists(Path.Combine(Old, "motions")));   // not empty → kept
        Assert.Single(_warn);
    }

    [Fact]
    public void Nothing_to_move_is_quiet_and_a_second_run_does_nothing()
    {
        Assert.Equal(new DataFolderMigration.Result[2], Run());   // no old folder at all
        Touch(Path.Combine(Old, "poses", "1.vpd"));
        Run();
        _info.Clear();
        var again = Run();
        Assert.Equal(new DataFolderMigration.Result[2], again);
        Assert.Empty(_info);
        Assert.True(File.Exists(Path.Combine(NewData, "poses", "1.vpd")));
    }

    [Fact]
    public void Empty_old_folders_are_removed_without_a_log_line()
    {
        Directory.CreateDirectory(Path.Combine(Old, "motions"));
        Directory.CreateDirectory(Path.Combine(Old, "poses"));
        Run();
        Assert.False(Directory.Exists(Old));
        Assert.False(Directory.Exists(NewData));   // nothing to put there → not created
        Assert.Empty(_info);
    }

    [Fact]
    public void Other_plugins_folders_beside_it_are_never_touched()
    {
        var exp = Touch(Path.Combine(_root, "plugindata", "experiment", "motions", "x.vmd"));
        Touch(Path.Combine(Old, "motions", "x.vmd"));
        Run();
        Assert.True(File.Exists(exp));
    }

    [Fact]
    public void A_failing_move_is_logged_and_the_rest_carry_on()
    {
        Touch(Path.Combine(Old, "poses", "a.vpd"));
        Touch(Path.Combine(Old, "poses", "b.vpd"));
        var r = Run(new FailOn("a.vpd"));
        Assert.Equal(new DataFolderMigration.Result(1, 0, 1), r[1]);
        Assert.True(File.Exists(Path.Combine(Old, "poses", "a.vpd")));
        Assert.True(File.Exists(Path.Combine(NewData, "poses", "b.vpd")));
        Assert.Contains(_info, l => l.Contains("poses 1 moved, 0 skipped (exists), 1 failed"));
    }

    private sealed class FailOn : IFileOps
    {
        private readonly string _name;
        public FailOn(string name) => _name = name;
        public bool DirExists(string path) => RealFileOps.Instance.DirExists(path);
        public bool Exists(string path) => RealFileOps.Instance.Exists(path);
        public IEnumerable<string> Entries(string dir) => RealFileOps.Instance.Entries(dir);
        public void CreateDir(string path) => RealFileOps.Instance.CreateDir(path);
        public bool DeleteDirIfEmpty(string path) => RealFileOps.Instance.DeleteDirIfEmpty(path);

        public void Move(string from, string to)
        {
            if (Path.GetFileName(from) == _name) throw new IOException("locked");
            RealFileOps.Instance.Move(from, to);
        }
    }
}
