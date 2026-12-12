using DeskSphere.Core;
using DeskSphere.Windows;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DeskSphere.Windows.Tests;

public sealed class IconVisibilityServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "desksphere-visibility-" + Guid.NewGuid().ToString("N"));
    private readonly string _desktop;
    private readonly DeskStore _store;
    private readonly IconVisibilityService _service;

    public IconVisibilityServiceTests()
    {
        _desktop = Path.Combine(_root, "desktop");
        Directory.CreateDirectory(_desktop);
        _store = new DeskStore(Path.Combine(_root, "config.db"));
        _service = new IconVisibilityService(() => _desktop, _root, Path.Combine(_root, "public"));
    }

    private DesktopProfile Profile(string slug)
    {
        var profile = new DesktopProfile { Name = slug, Slug = slug, DesktopFolderPath = Path.Combine(_root, "profiles", slug) };
        _store.UpsertProfile(profile);
        return profile;
    }

    [Fact]
    public void Reconcile_RestoresEachProfilesSelectedFilesAcrossRepeatedSwitches()
    {
        var pro = Profile("pro");
        var dev = Profile("dev");
        File.WriteAllText(Path.Combine(_desktop, "Pro.lnk"), "pro");
        File.WriteAllText(Path.Combine(_desktop, "Dev.txt"), "dev");
        _service.ScanCatalog(_store);
        string proKey = IconVisibilityPlanner.KeyFor(DesktopItemKind.User, "Pro.lnk");
        string devKey = IconVisibilityPlanner.KeyFor(DesktopItemKind.User, "Dev.txt");
        _store.SetIconVisibility(pro.Id, devKey, false);
        _store.SetIconVisibility(dev.Id, proKey, false);

        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(0, _service.ReconcileProfile(_store, pro).Unavailable);
            Assert.True(File.Exists(Path.Combine(_desktop, "Pro.lnk")));
            Assert.False(File.Exists(Path.Combine(_desktop, "Dev.txt")));
            Assert.Equal(0, _service.ReconcileProfile(_store, dev).Unavailable);
            Assert.False(File.Exists(Path.Combine(_desktop, "Pro.lnk")));
            Assert.Equal("dev", File.ReadAllText(Path.Combine(_desktop, "Dev.txt")));
        }

        _store.SetIconVisibility(dev.Id, proKey, true);
        Assert.Equal(0, _service.ReconcileProfile(_store, dev).Unavailable);
        Assert.Equal("pro", File.ReadAllText(Path.Combine(_desktop, "Pro.lnk")));
    }

    [Fact]
    public void Reconcile_ReportsCollisionWithoutDeletingEitherFile()
    {
        var profile = Profile("pro");
        var desktopFile = Path.Combine(_desktop, "Notes.txt");
        var stash = _service.StashDirForSlug(profile.Slug);
        Directory.CreateDirectory(stash);
        File.WriteAllText(desktopFile, "desktop");
        File.WriteAllText(Path.Combine(stash, "Notes.txt"), "stash");
        _service.ScanCatalog(_store);
        _store.SetIconVisibility(profile.Id, IconVisibilityPlanner.KeyFor(DesktopItemKind.User, "Notes.txt"), false);

        Assert.Equal(1, _service.ReconcileProfile(_store, profile).Unavailable);
        Assert.Equal("desktop", File.ReadAllText(desktopFile));
        Assert.Equal("stash", File.ReadAllText(Path.Combine(stash, "Notes.txt")));
    }

    public void Dispose()
    {
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }
}
