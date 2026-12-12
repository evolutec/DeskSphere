using DeskSphere.Core;
using Xunit;

namespace DeskSphere.Core.Tests;

public class IconVisibilityTests
{
    private static DesktopCatalogItem User(string fileName) =>
        new(IconVisibilityPlanner.KeyFor(DesktopItemKind.User, fileName), fileName, DesktopItemKind.User);

    private static DesktopCatalogItem Public(string fileName) =>
        new(IconVisibilityPlanner.KeyFor(DesktopItemKind.Public, fileName), fileName, DesktopItemKind.Public);

    [Fact]
    public void Planner_VisibleHiddenAndPublicRules()
    {
        var vscode = User("Code.lnk");      // visible, absent du profil, présent en stash -> MoveFromStash
        var docs = User("Docs");            // dossier réel visible, absent partout -> Unavailable (pas de copie)
        var hidden = User("Secret.lnk");    // caché, présent dans le profil -> MoveToStash
        var team = User("Teams.lnk");       // visible, absent, raccourci dispo en externe -> CopyLinkFromExternal
        var pub = Public("Edge.lnk");       // public : jamais planifié

        var catalog = new[] { vscode, docs, hidden, team, pub };
        var visibility = new Dictionary<string, bool> { [hidden.ItemKey] = false };
        var inFolder = new HashSet<string> { hidden.ItemKey };
        var inStash = new HashSet<string> { vscode.ItemKey };
        var external = new Dictionary<string, bool> { [team.ItemKey] = true };

        var plan = IconVisibilityPlanner.Plan(catalog, visibility, inFolder, inStash, external);
        var byKey = plan.ToDictionary(p => p.Item.ItemKey, p => p.Action);

        Assert.Equal(IconSyncAction.MoveFromStash, byKey[vscode.ItemKey]);
        Assert.Equal(IconSyncAction.Unavailable, byKey[docs.ItemKey]);
        Assert.Equal(IconSyncAction.MoveToStash, byKey[hidden.ItemKey]);
        Assert.Equal(IconSyncAction.CopyLinkFromExternal, byKey[team.ItemKey]);
        Assert.False(byKey.ContainsKey(pub.ItemKey));
    }

    [Fact]
    public void Planner_ExternalStashAndRealFile_MoveFromExternal()
    {
        var real = User("Notes.txt");      // fichier réel dans le stash d'un autre profil -> déplacement
        var doc = User("DocFinal.pdf");    // fichier réel dans un dossier externe -> déplacement (rapatriement)
        var plan = IconVisibilityPlanner.Plan(
            new[] { real, doc },
            new Dictionary<string, bool>(),
            new HashSet<string>(), new HashSet<string>(),
            new Dictionary<string, bool> { [real.ItemKey] = true, [doc.ItemKey] = true },
            new HashSet<string> { real.ItemKey });
        var byKey = plan.ToDictionary(p => p.Item.ItemKey, p => p.Action);
        Assert.Equal(IconSyncAction.MoveFromExternal, byKey[real.ItemKey]);
        Assert.Equal(IconSyncAction.MoveFromExternal, byKey[doc.ItemKey]);
    }

    [Fact]
    public void Planner_DefaultVisibleAndHiddenAbsentIsNone()
    {
        var a = User("A.lnk");
        var plan = IconVisibilityPlanner.Plan(
            new[] { a },
            new Dictionary<string, bool> { [a.ItemKey] = false },
            new HashSet<string>(), new HashSet<string>(), new Dictionary<string, bool>());
        Assert.Single(plan);
        Assert.Equal(IconSyncAction.None, plan[0].Action);
    }
}

public sealed class IconVisibilityStoreTests : IDisposable
{
    private readonly string _dir;
    private readonly string _dbPath;

    public IconVisibilityStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "desksphere-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "test.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* verrous transitoires */ }
    }

    [Fact]
    public void Catalog_AndVisibility_RoundTrip()
    {
        using var store = new DeskStore(_dbPath);
        var profile = new DesktopProfile { Name = "DEV", Slug = "dev" };
        store.UpsertProfile(profile);

        var item = new DesktopCatalogItem(
            IconVisibilityPlanner.KeyFor(DesktopItemKind.User, "Code.lnk"), "Code.lnk", DesktopItemKind.User);
        store.UpsertCatalogItems(new[] { item });
        store.UpsertCatalogItems(new[] { item }); // idempotent (upsert)

        Assert.Single(store.ListCatalogItems());
        Assert.Empty(store.GetIconVisibilityMap(profile.Id));

        store.SetIconVisibility(profile.Id, item.ItemKey, visible: false);
        Assert.False(store.GetIconVisibilityMap(profile.Id)[item.ItemKey]);

        store.SetIconVisibility(profile.Id, item.ItemKey, visible: true);
        Assert.True(store.GetIconVisibilityMap(profile.Id)[item.ItemKey]);
    }
}
