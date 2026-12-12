using DeskSphere.Core;

namespace DeskSphere.Windows;

public sealed record IconSyncResult(int StagedShown, int StagedHidden, int Unavailable, string Detail);

/// <summary>
/// Visibilité des icônes par profil par staging de fichiers (plan v2, phase icônes).
///
/// Windows n'offre aucun masquage unitaire d'icône de bureau et ne re-résout pas le
/// dossier Bureau connu (FOLDERID_Desktop) après un changement de registre sans
/// redémarrage d'Explorer (vérifié en réel sur build 26300) : la redirection de
/// dossier par profil — ancienne approche — ne change donc RIEN à l'écran en direct.
///
/// Modèle retenu : le registre reste sur le dossier Bureau d'origine, et le staging
/// opère sur LE dossier réellement affiché par Explorer (valeur courante du registre) :
///   visible -> le fichier est dans le dossier affiché
///   caché   -> rangé dans %LOCALAPPDATA%\DeskSphere\HiddenIcons\{slug}\ (même volume)
/// Explorer voit les fichiers partir/revenir en direct (surveillance du dossier).
/// Les raccourcis absents sont copiés depuis une source externe ; les fichiers réels
/// sont déplacés (jamais copiés entre dossiers, pour éviter les divergences).
/// Une icône nouvellement créée sur le bureau est scopée au profil actif au moment
/// du scan (visible chez lui, cachée chez les autres) : comportement « fichiers propres ».
/// Le Bureau public (C:\Users\Public\Desktop) est listé mais jamais déplacé.
/// </summary>
public sealed class IconVisibilityService
{
    private readonly Func<string?> _getDesktopFolder;
    private readonly string _root;
    private readonly string _publicDesktopDir;

    public IconVisibilityService()
        : this(new DesktopFolderService().GetCurrentDesktopFolder, DeskPaths.Root,
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory))
    {
    }

    internal IconVisibilityService(Func<string?> getDesktopFolder, string root, string publicDesktopDir)
    {
        _getDesktopFolder = getDesktopFolder;
        _root = root;
        _publicDesktopDir = publicDesktopDir;
    }

    public string StashDirForSlug(string slug) =>
        Path.Combine(_root, "HiddenIcons", slug);

    /// <summary>
    /// Balaye dossier affiché, dossier d'origine, dossiers de profils, stashs et Bureau public,
    /// et met à jour le catalogue en base. Les icônes JAMAIS vues sont scopées au profil actif
    /// (visibles chez lui seul) ; passer <paramref name="activeProfileId"/>=null pour ne rien scoper
    /// (premier remplissage : tout visible partout par défaut).
    /// Retourne le nombre total d'entrées connues.
    /// </summary>
    public int ScanCatalog(DeskStore store, string? activeProfileId = null)
    {
        var existingKeys = store.ListCatalogItems().Select(i => i.ItemKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<string, DesktopCatalogItem>();

        void ScanUserDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            foreach (var entry in TopLevelEntries(dir))
            {
                if (string.Equals(entry.Name, "desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                var item = new DesktopCatalogItem(
                    IconVisibilityPlanner.KeyFor(DesktopItemKind.User, entry.Name),
                    entry.Name, DesktopItemKind.User);
                found[item.ItemKey] = item;
            }
        }

        ScanUserDir(_getDesktopFolder());
        // Le dossier d'origine (avant l'ancien modèle par redirection) peut être le seul
        // endroit où vivent encore les icônes : indispensable au catalogue.
        ScanUserDir(store.GetMeta("desktopFolder.beforeFirstSwitch"));
        foreach (var profile in store.ListProfiles(includeDeleted: true))
        {
            ScanUserDir(string.IsNullOrWhiteSpace(profile.DesktopFolderPath)
                ? DeskPaths.DesktopFolderForSlug(profile.Slug)
                : profile.DesktopFolderPath);
            ScanUserDir(StashDirForSlug(profile.Slug));
        }

        if (Directory.Exists(_publicDesktopDir))
        {
            foreach (var entry in TopLevelEntries(_publicDesktopDir))
            {
                if (string.Equals(entry.Name, "desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                var item = new DesktopCatalogItem(
                    IconVisibilityPlanner.KeyFor(DesktopItemKind.Public, entry.Name),
                    entry.Name, DesktopItemKind.Public);
                found[item.ItemKey] = item;
            }
        }

        store.UpsertCatalogItems(found.Values);

        // Nouvelles icônes : scopées au profil actif (créées sous lui), cachées ailleurs.
        if (activeProfileId is not null)
        {
            var newUserKeys = found.Values
                .Where(i => i.Kind == DesktopItemKind.User && !existingKeys.Contains(i.ItemKey))
                .Select(i => i.ItemKey).ToList();
            if (newUserKeys.Count > 0)
            {
                foreach (var profile in store.ListProfiles())
                {
                    bool visible = profile.Id == activeProfileId;
                    foreach (var key in newUserKeys)
                        store.SetIconVisibility(profile.Id, key, visible);
                }
                FileLog.Write("icons", $"Scan : {newUserKeys.Count} nouvelle(s) icône(s) scopée(s) au profil actif");
            }
        }

        // Journal seulement si le catalogue a bougé (scan périodique silencieux sinon).
        if (found.Count != existingKeys.Count || found.Keys.Any(k => !existingKeys.Contains(k)))
            FileLog.Write("icons", $"Catalogue scanné : {found.Count} entrées");
        return found.Count;
    }

    /// <summary>Applique la sélection de visibilité du profil au dossier réellement affiché par Explorer.</summary>
    public IconSyncResult ReconcileProfile(DeskStore store, DesktopProfile profile)
    {
        // LE dossier qu'Explorer affiche : la valeur courante du registre (pas le dossier du profil).
        string targetFolder = _getDesktopFolder()
            ?? (string.IsNullOrWhiteSpace(profile.DesktopFolderPath)
                ? DeskPaths.DesktopFolderForSlug(profile.Slug)
                : profile.DesktopFolderPath);
        string stash = StashDirForSlug(profile.Slug);
        Directory.CreateDirectory(targetFolder);
        Directory.CreateDirectory(stash);

        var catalog = store.ListCatalogItems();
        var inFolder = TopLevelEntries(targetFolder)
            .ToDictionary(e => IconVisibilityPlanner.KeyFor(DesktopItemKind.User, e.Name),
                e => e.FullPath, StringComparer.OrdinalIgnoreCase);
        var inStash = TopLevelEntries(stash)
            .ToDictionary(e => IconVisibilityPlanner.KeyFor(DesktopItemKind.User, e.Name),
                e => e.FullPath, StringComparer.OrdinalIgnoreCase);

        // Sources externes, par priorité : stashs des autres profils (déplacement),
        // dossier d'origine sauvegardé, dossiers des autres profils (héritage ancien modèle).
        var external = new Dictionary<string, (string Path, bool InStash)>(StringComparer.OrdinalIgnoreCase);
        void AddExternal(string? dir, bool inStash)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(targetFolder), StringComparison.OrdinalIgnoreCase)) return;
            foreach (var entry in TopLevelEntries(dir))
            {
                string key = IconVisibilityPlanner.KeyFor(DesktopItemKind.User, entry.Name);
                if (!external.ContainsKey(key)) external[key] = (entry.FullPath, inStash);
            }
        }

        if (DesktopFolderService.IsDeskSphereProfileFolder(targetFolder))
            FileLog.Write("icons", $"Attention : la cible est un dossier de profil legacy ({targetFolder}) — réparation registre requise avant staging visible.");

        var allProfiles = store.ListProfiles(includeDeleted: true);
        foreach (var other in allProfiles.Where(p => p.Id != profile.Id))
            AddExternal(StashDirForSlug(other.Slug), inStash: true);

        // Héritage ancien modèle : le dossier Desktops\{slug} de CE profil peut encore contenir
        // des fichiers visibles pour lui (l'ancien staging y écrivait).
        AddExternal(string.IsNullOrWhiteSpace(profile.DesktopFolderPath)
            ? DeskPaths.DesktopFolderForSlug(profile.Slug)
            : profile.DesktopFolderPath, inStash: false);

        AddExternal(store.GetMeta("desktopFolder.beforeFirstSwitch"), inStash: false);
        foreach (var other in allProfiles.Where(p => p.Id != profile.Id))
            AddExternal(string.IsNullOrWhiteSpace(other.DesktopFolderPath)
                ? DeskPaths.DesktopFolderForSlug(other.Slug)
                : other.DesktopFolderPath, inStash: false);

        var plan = IconVisibilityPlanner.Plan(
            catalog,
            store.GetIconVisibilityMap(profile.Id),
            new HashSet<string>(inFolder.Keys, StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(inStash.Keys, StringComparer.OrdinalIgnoreCase),
            external.Keys.ToDictionary(k => k, _ => true, StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(external.Where(kv => kv.Value.InStash).Select(kv => kv.Key), StringComparer.OrdinalIgnoreCase));

        int shown = 0, hidden = 0, unavailable = 0;
        foreach (var planned in plan)
        {
            string fileName = planned.Item.FileName;
            string destInFolder = Path.Combine(targetFolder, fileName);
            string destInStash = Path.Combine(stash, fileName);
            try
            {
                switch (planned.Action)
                {
                    case IconSyncAction.MoveFromStash:
                        MoveEntry(Path.Combine(stash, fileName), destInFolder);
                        shown++;
                        break;
                    case IconSyncAction.MoveFromExternal:
                        if (external.TryGetValue(planned.Item.ItemKey, out var ext))
                        {
                            MoveEntry(ext.Path, destInFolder);
                            shown++;
                        }
                        else unavailable++;
                        break;
                    case IconSyncAction.CopyLinkFromExternal:
                        if (external.TryGetValue(planned.Item.ItemKey, out var src))
                        {
                            File.Copy(src.Path, destInFolder, overwrite: false);
                            shown++;
                        }
                        else unavailable++;
                        break;
                    case IconSyncAction.MoveToStash:
                        MoveEntry(destInFolder, destInStash);
                        hidden++;
                        break;
                    case IconSyncAction.Unavailable:
                        FileLog.Write("icons", $"Icône introuvable pour {profile.Name} : {fileName}");
                        unavailable++;
                        break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Conflit (fichier recréé, verrouillé…) : on journalise et on continue les autres icônes.
                FileLog.Write("icons", $"Staging '{fileName}' ({planned.Action}) échoué : {ex.Message}");
                unavailable++;
            }
        }

        var result = new IconSyncResult(shown, hidden, unavailable,
            $"affichées restaurées: {shown}, cachées rangées: {hidden}, indisponibles: {unavailable}");
        FileLog.Write("icons", $"Reconcile {profile.Slug} -> {targetFolder} : {result.Detail}");
        return result;
    }

    /// <summary>
    /// « Tout restaurer » (bouton onglet État) : remet dans le dossier affiché tous les fichiers
    /// rangés dans les stashs de tous les profils. En cas de doublon, la première copie gagne
    /// et les autres restent dans leur stash (rien n'est écrasé). Retourne le nombre restauré.
    /// </summary>
    public int RestoreAllStashed(DeskStore store)
    {
        string targetFolder = _getDesktopFolder()
            ?? store.GetMeta("desktopFolder.beforeFirstSwitch")
            ?? throw new InvalidOperationException("Dossier Bureau affiché introuvable.");
        Directory.CreateDirectory(targetFolder);
        int restored = 0;
        foreach (var profile in store.ListProfiles(includeDeleted: true))
        {
            string stash = StashDirForSlug(profile.Slug);
            if (!Directory.Exists(stash)) continue;
            foreach (var entry in TopLevelEntries(stash).ToList())
            {
                string dest = Path.Combine(targetFolder, entry.Name);
                if (File.Exists(dest) || Directory.Exists(dest)) continue;
                try { MoveEntry(entry.FullPath, dest); restored++; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    FileLog.Write("icons", $"Restauration '{entry.Name}' échouée : {ex.Message}");
                }
            }
        }
        if (restored > 0) FileLog.Write("icons", $"Restauration complète : {restored} icône(s) remises sur le bureau");
        return restored;
    }

    private sealed record TopEntry(string Name, string FullPath);

    private static IEnumerable<TopEntry> TopLevelEntries(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir))
            yield return new TopEntry(Path.GetFileName(file), file);
        foreach (var subdir in Directory.EnumerateDirectories(dir))
            yield return new TopEntry(Path.GetFileName(subdir), subdir);
    }

    private static void MoveEntry(string source, string dest)
    {
        if (File.Exists(dest) || Directory.Exists(dest))
            throw new IOException($"Destination déjà présente : {dest}");
        if (Directory.Exists(source))
        {
            try { Directory.Move(source, dest); }
            catch (IOException)
            {
                // Volume différent (dossier d'origine hors %LOCALAPPDATA%) : copie récursive puis suppression.
                CopyDirectory(source, dest);
                Directory.Delete(source, recursive: true);
            }
        }
        else
        {
            File.Move(source, dest);
        }
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: false);
        foreach (var sub in Directory.EnumerateDirectories(source))
            CopyDirectory(sub, Path.Combine(dest, Path.GetFileName(sub)));
    }
}
