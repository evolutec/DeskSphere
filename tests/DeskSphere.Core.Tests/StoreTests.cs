using DeskSphere.Automation;
using DeskSphere.Core;
using Xunit;

namespace DeskSphere.Core.Tests;

public sealed class StoreTests : IDisposable
{
    private readonly string _dir;
    private readonly string _dbPath;

    public StoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "desksphere-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "test.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* verrous SQLite transitoires */ }
    }

    [Fact]
    public void Profiles_CreateListSoftDelete()
    {
        using var store = new DeskStore(_dbPath);
        var dev = new DesktopProfile { Name = "DEV", Slug = "dev" };
        store.UpsertProfile(dev);

        var fetched = store.GetProfile("dev");
        Assert.NotNull(fetched);
        Assert.Equal("DEV", fetched!.Name);
        Assert.Single(store.ListProfiles());

        store.SoftDeleteProfile(dev.Id);
        Assert.Empty(store.ListProfiles());
        Assert.Single(store.ListProfiles(includeDeleted: true));
    }

    [Fact]
    public void Profile_TaskbarPins_RoundTrip()
    {
        using var store = new DeskStore(_dbPath);
        var p = new DesktopProfile { Name = "DEV", Slug = "dev" };
        p.PinnedTaskbarItems.Add(@"C:\Apps\Chrome.lnk");
        p.PinnedTaskbarItems.Add("notepad");
        store.UpsertProfile(p);

        var fetched = store.GetProfile("dev");
        Assert.NotNull(fetched);
        Assert.Equal(new[] { @"C:\Apps\Chrome.lnk", "notepad" }, fetched!.PinnedTaskbarItems);

        fetched.PinnedTaskbarItems.Clear();
        store.UpsertProfile(fetched);
        Assert.Empty(store.GetProfile("dev")!.PinnedTaskbarItems);
    }

    [Fact]
    public void IconLayout_SaveAndReload()
    {
        using var store = new DeskStore(_dbPath);
        var p = new DesktopProfile { Name = "PRO", Slug = "pro" };
        store.UpsertProfile(p);

        store.SaveIconLayout(p.Id, new[]
        {
            new IconLayoutItem("Outlook.lnk", "primary", 144, 100, 200),
            new IconLayoutItem("Teams.lnk", "primary", 144, 100, 320),
        });

        var loaded = store.LoadIconLayout(p.Id);
        Assert.Equal(2, loaded.Count);
        Assert.Contains(loaded, i => i.ItemName == "Outlook.lnk" && i.PosX == 100 && i.PosY == 200);
    }

    [Fact]
    public void IconLayout_SavingOneProfileDoesNotChangeAnother()
    {
        using var store = new DeskStore(_dbPath);
        var dev = new DesktopProfile { Name = "DEV", Slug = "dev" };
        var pro = new DesktopProfile { Name = "PRO", Slug = "pro" };
        store.UpsertProfile(dev);
        store.UpsertProfile(pro);

        store.SaveIconLayout(dev.Id, new[]
        {
            new IconLayoutItem("Browser", "primary", 144, 100, 200),
            new IconLayoutItem("Editor", "primary", 144, 100, 320),
        });
        store.SaveIconLayout(pro.Id, new[]
        {
            new IconLayoutItem("Browser", "primary", 144, 400, 200),
            new IconLayoutItem("Editor", "primary", 144, 400, 320),
        });

        store.SaveIconLayout(dev.Id, new[]
        {
            new IconLayoutItem("Browser", "primary", 144, 180, 240),
            new IconLayoutItem("Editor", "primary", 144, 100, 320),
        });

        Assert.Contains(store.LoadIconLayout(dev.Id), i => i.ItemName == "Browser" && i.PosX == 180 && i.PosY == 240);
        Assert.Contains(store.LoadIconLayout(pro.Id), i => i.ItemName == "Browser" && i.PosX == 400 && i.PosY == 200);
    }

    [Fact]
    public void IconLayoutItem_UpsertSingle_PreservesOthers()
    {
        using var store = new DeskStore(_dbPath);
        var p = new DesktopProfile { Name = "PRO", Slug = "pro" };
        store.UpsertProfile(p);
        store.SaveIconLayout(p.Id, new[]
        {
            new IconLayoutItem("Outlook.lnk", "primary", 144, 100, 200),
            new IconLayoutItem("Teams.lnk", "primary", 144, 100, 320),
        });

        // Gestion individuelle : déplacer UN icône ne touche pas la ligne de l'autre.
        store.SaveIconLayoutItem(p.Id, new IconLayoutItem("Outlook.lnk", "primary", 144, 180, 440));
        var loaded = store.LoadIconLayout(p.Id);
        Assert.Equal(2, loaded.Count);
        Assert.Contains(loaded, i => i.ItemName == "Outlook.lnk" && i.PosX == 180 && i.PosY == 440);
        Assert.Contains(loaded, i => i.ItemName == "Teams.lnk" && i.PosX == 100 && i.PosY == 320);

        // Nouvel icône individuel : ajout sans remplacement des autres.
        store.SaveIconLayoutItem(p.Id, new IconLayoutItem("Kilo.lnk", "primary", 144, 260, 200));
        Assert.Equal(3, store.LoadIconLayout(p.Id).Count);
    }

    [Fact]
    public void IconLayoutItem_MovingBetweenMonitorsReplacesOldPosition()
    {
        using var store = new DeskStore(_dbPath);
        var profile = new DesktopProfile { Name = "PRO", Slug = "pro" };
        store.UpsertProfile(profile);
        store.SaveIconLayoutItem(profile.Id, new IconLayoutItem("Editor", "primary", 96, 100, 200));
        store.SaveIconLayoutItem(profile.Id, new IconLayoutItem("editor", @"monitor:\\.\DISPLAY2", 96, 30, 40));

        var saved = Assert.Single(store.LoadIconLayout(profile.Id));
        Assert.Equal(@"monitor:\\.\DISPLAY2", saved.MonitorId);
        Assert.Equal(30, saved.PosX);
    }

    [Fact]
    public void IconLayout_HiddenItemPositionSurvivesVisibleSnapshotAndCanBeRestored()
    {
        using var store = new DeskStore(_dbPath);
        var profile = new DesktopProfile { Name = "PRO", Slug = "pro" };
        store.UpsertProfile(profile);
        store.UpsertCatalogItems(new[]
        {
            new DesktopCatalogItem("u:editor.lnk", "Editor.lnk", DesktopItemKind.User),
            new DesktopCatalogItem("u:browser.lnk", "Browser.lnk", DesktopItemKind.User),
        });
        var editor = new IconLayoutItem("Editor", "primary", 96, 10, 20);
        var browser = new IconLayoutItem("Browser", "primary", 96, 30, 40);
        store.SaveIconLayout(profile.Id, new[] { editor, browser });
        store.SetIconVisibility(profile.Id, "u:browser.lnk", false);
        store.SaveVisibleIconLayout(profile.Id, new[] { editor with { PosX = 50 } });
        Assert.Single(store.LoadVisibleIconLayout(profile.Id));
        Assert.Contains(store.LoadIconLayout(profile.Id), i => i.ItemName == "Browser" && i.PosX == 30);
        store.SetIconVisibility(profile.Id, "u:browser.lnk", true);
        Assert.Equal(2, store.LoadVisibleIconLayout(profile.Id).Count);
    }

    [Fact]
    public void IconLayoutCoordinates_PreservesMonitorRelativePositionWhenTopologyChanges()
    {
        var item = new IconLayoutItem("Editor", "primary", 96, 100, 50);
        var saved = IconLayoutCoordinates.ToMonitorRelative(item, "DISPLAY2", -1920, -100, -1920, 0);
        Assert.Equal("monitor:DISPLAY2", saved.MonitorId);
        Assert.Equal((100, 150), (saved.PosX, saved.PosY));

        var restored = IconLayoutCoordinates.ToView(saved, 1920, 0, 0, 0, 96);
        Assert.Equal((2020, 150), (restored.PosX, restored.PosY));
    }

    [Fact]
    public void IconLayoutCoordinates_ScalesRelativePositionNotMonitorOrigin()
    {
        var saved = new IconLayoutItem("Editor", "monitor:DISPLAY2", 96, 100, 50);
        var restored = IconLayoutCoordinates.ToView(saved, 1920, -100, 0, -100, 144);
        Assert.Equal((2070, 75), (restored.PosX, restored.PosY));
    }

    [Fact]
    public void IconLayoutCapture_RejectsMissingVisibleItemsButAllowsHiddenOnes()
    {
        var a = new IconLayoutItem("Editor", "primary", 96, 10, 20);
        var b = new IconLayoutItem("Browser", "primary", 96, 30, 40);
        var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Editor", "Browser" };
        Assert.False(IconLayoutCapture.ContainsExpectedSavedItems(new[] { a }, new[] { a, b }, visible));
        visible.Remove("Browser");
        Assert.True(IconLayoutCapture.ContainsExpectedSavedItems(new[] { a }, new[] { a, b }, visible));
    }

    [Fact]
    public void ExpectedSnapshotNames_ExcludesHiddenIncludesPublicStripped()
    {
        using var store = new DeskStore(_dbPath);
        var p = new DesktopProfile { Name = "PRO", Slug = "pro" };
        store.UpsertProfile(p);
        store.UpsertCatalogItems(new[]
        {
            new DesktopCatalogItem("u:outlook.lnk", "Outlook.lnk", DesktopItemKind.User),
            new DesktopCatalogItem("u:teams.lnk", "Teams.lnk", DesktopItemKind.User),
            new DesktopCatalogItem("u:notes.txt", "notes.txt", DesktopItemKind.User),
            new DesktopCatalogItem("p:corbeille", "Corbeille", DesktopItemKind.Public),
        });
        store.SetIconVisibility(p.Id, "u:teams.lnk", false);

        var expected = store.ExpectedSnapshotNames(p.Id);
        Assert.Contains("Outlook", expected);          // .lnk retiré (nom snapshot Explorer)
        Assert.Contains("notes", expected);            // .txt retiré aussi (extension masquée par Explorer)
        Assert.Contains("Corbeille", expected);        // public toujours présent
        Assert.DoesNotContain("Teams", expected);      // caché pour ce profil
        Assert.DoesNotContain("Teams.lnk", expected);
    }

    [Fact]
    public void Backup_ProducesClosedFile()
    {
        using var store = new DeskStore(_dbPath);
        store.UpsertProfile(new DesktopProfile { Name = "IA", Slug = "ia" });
        string backup = Path.Combine(_dir, "backup.db");
        store.BackupTo(backup);
        Assert.True(File.Exists(backup));
        Assert.True(new FileInfo(backup).Length > 0);
    }

    [Fact]
    public void Automations_AndSchedules_RoundTrip()
    {
        using var store = new DeskStore(_dbPath);
        var p = new DesktopProfile { Name = "PERSO", Slug = "perso" };
        store.UpsertProfile(p);

        int ruleId = store.AddAutomation(new AutomationRule
        {
            DesktopId = p.Id,
            TriggerType = TriggerType.DesktopSwitch,
            ActionType = ActionType.Notify,
            ParamsJson = """{"title":"Salut"}""",
        });
        Assert.Single(store.ListAutomations(p.Id));
        store.DeleteAutomation(ruleId);
        Assert.Empty(store.ListAutomations(p.Id));

        int schedId = store.AddSchedule(new ScheduleEntry { DesktopId = p.Id, TimeOfDay = "18:00" });
        var sched = store.ListSchedules();
        Assert.Single(sched);
        Assert.Equal(schedId, sched[0].Id);
        store.MarkScheduleFired(schedId, DateTimeOffset.Now);
        Assert.NotNull(store.ListSchedules()[0].LastFiredAt);
    }
}
