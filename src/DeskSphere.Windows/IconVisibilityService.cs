using DeskSphere.Core;

namespace DeskSphere.Windows;

public sealed record IconSyncResult(int StagedShown, int StagedHidden, int Unavailable, string Detail);

/// <summary>Origine de l'ajout d'un élément à un profil via « Envoyer vers » (voir AddItemToProfile).</summary>
public enum AddToProfileOutcome
{
    /// <summary>L'élément était déjà un élément du Bureau (dossier affiché, stash, dossiers de profils) : seule la visibilité du profil cible a été activée.</summary>
    KnownDesktopItem,
    /// <summary>L'élément venait d'ailleurs : il a été COPIÉ sur le Bureau (profil actif) ou dans le stash du profil cible (sinon).</summary>
    CopiedIntoDesktop,
    /// <summary>L'élément est sur le Bureau public : visible dans tous les profils, rien à faire.</summary>
    PublicDesktopItem,
}

public sealed record AddToProfileResult(AddToProfileOutcome Outcome, string ItemKey, string Message);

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
        // Purge des entrées dont le fichier a disparu partout : sans cela, le catalogue
        // conserve des lignes fantômes et chaque scan ultérieur croit détecter un changement.
        store.DeleteCatalogItemsNotIn(found.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));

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
    /// « Envoyer vers → DeskSphere – Ajouter au profil N » (menu contextuel Explorer) :
    /// rend <paramref name="sourcePath"/> visible dans <paramref name="target"/> uniquement.
    /// - Élément déjà connu du Bureau (dossier affiché, dossier d'origine, Desktops\{slug},
    ///   stashs) : activation de sa visibilité pour le profil cible (aucun déplacement ;
    ///   si la cible est le profil actif, l'appelant réconcilie via SetActiveIconVisibility).
    /// - Élément externe (ex. raccourci dans Téléchargements) : COPIÉ (jamais déplacé) dans le
    ///   dossier affiché si la cible est active, sinon dans le stash de la cible — ainsi il
    ///   reste caché sur le bureau courant et sera restauré par le planner à la bascule.
    ///   Catalogue + visibilités explicites sont posés AVANT tout nouveau scan (le scan
    ///   scoperait sinon la nouveauté au profil actif).
    /// - Bureau public : déjà visible partout, rien n'est déplacé.
    /// </summary>
    public AddToProfileResult AddItemToProfile(DeskStore store, DesktopProfile target, string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new InvalidOperationException("Aucun élément à ajouter au profil.");

        string fullSource;
        try { fullSource = Path.GetFullPath(sourcePath.Trim().Trim('"')); }
        catch (Exception ex) { throw new InvalidOperationException($"Chemin invalide : {sourcePath} ({ex.Message})"); }

        if (!File.Exists(fullSource) && !Directory.Exists(fullSource))
            throw new InvalidOperationException($"Élément introuvable : {fullSource}");

        string fileName = Path.GetFileName(fullSource.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(fileName) || string.Equals(fileName, "desktop.ini", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Cet élément ne peut pas être ajouté à un profil : {fileName}");

        string? sourceDir = Path.GetDirectoryName(fullSource);
        string NormalizeDir(string dir) => Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        bool IsInDir(string? dir) =>
            !string.IsNullOrWhiteSpace(dir) && sourceDir is not null &&
            string.Equals(NormalizeDir(sourceDir), NormalizeDir(dir), StringComparison.OrdinalIgnoreCase);

        // Bureau public : partagé entre tous les utilisateurs, toujours affiché, jamais déplacé.
        if (IsInDir(_publicDesktopDir))
        {
            string publicKey = IconVisibilityPlanner.KeyFor(DesktopItemKind.Public, fileName);
            store.UpsertCatalogItems(new[] { new DesktopCatalogItem(publicKey, fileName, DesktopItemKind.Public) });
            return new AddToProfileResult(AddToProfileOutcome.PublicDesktopItem, publicKey,
                $"« {fileName} » est sur le Bureau public : il est visible dans tous les profils.");
        }

        string? displayed = _getDesktopFolder();
        string? original = store.GetMeta("desktopFolder.beforeFirstSwitch");
        var knownDirs = new List<string?> { displayed, original };
        foreach (var profile in store.ListProfiles(includeDeleted: true))
        {
            knownDirs.Add(string.IsNullOrWhiteSpace(profile.DesktopFolderPath)
                ? DeskPaths.DesktopFolderForSlug(profile.Slug)
                : profile.DesktopFolderPath);
            knownDirs.Add(StashDirForSlug(profile.Slug));
        }

        string itemKey = IconVisibilityPlanner.KeyFor(DesktopItemKind.User, fileName);
        string? activeId = store.GetMeta("activeProfileId");
        var activeProfile = activeId is null ? null : store.GetProfile(activeId);
        bool targetIsActive = activeProfile is not null && activeProfile.Id == target.Id;

        if (knownDirs.Any(IsInDir))
        {
            // Élément du Bureau déjà là : cataloguer (scope provisoire au profil actif si
            // nouveauté) puis activer chez la cible. Aucun fichier n'est déplacé ici :
            // le planner le rangera/restaurera au prochain staging du profil concerné.
            ScanCatalog(store, activeId);
            store.SetIconVisibility(target.Id, itemKey, true);
            FileLog.Write("icons", $"Ajout SendTo '{fileName}' (élément du Bureau) au profil {target.Slug}");
            return new AddToProfileResult(AddToProfileOutcome.KnownDesktopItem, itemKey,
                targetIsActive
                    ? $"« {fileName} » ajouté au profil « {target.Name} » : visible sur le bureau."
                    : $"« {fileName} » ajouté au profil « {target.Name} » : visible au prochain basculement vers ce profil.");
        }

        // Élément externe : copie (jamais de déplacement de l'original de l'utilisateur).
        string destDir = targetIsActive
            ? (displayed ?? original ?? target.DesktopFolderPath ?? DeskPaths.DesktopFolderForSlug(target.Slug))
            : StashDirForSlug(target.Slug);
        Directory.CreateDirectory(destDir);
        string destPath = Path.Combine(destDir, fileName);
        if (File.Exists(destPath) || Directory.Exists(destPath))
            throw new InvalidOperationException(
                $"Un élément nommé « {fileName} » existe déjà à destination ({destDir}). Renommez l'élément source ou supprimez l'existant, puis réessayez.");

        if (Directory.Exists(fullSource)) CopyDirectory(fullSource, destPath);
        else File.Copy(fullSource, destPath, overwrite: false);

        // Poser catalogue + visibilités explicites tout de suite : le prochain scan retrouvera
        // l'élément déjà catalogué et ne le scopera pas au profil actif par erreur.
        store.UpsertCatalogItems(new[] { new DesktopCatalogItem(itemKey, fileName, DesktopItemKind.User) });
        foreach (var profile in store.ListProfiles())
            store.SetIconVisibility(profile.Id, itemKey, profile.Id == target.Id);

        if (targetIsActive && displayed is not null)
            new DesktopFolderService().RefreshDesktopView(displayed);

        FileLog.Write("icons", $"Ajout SendTo '{fileName}' (copie depuis {fullSource}) au profil {target.Slug} -> {destPath}");
        return new AddToProfileResult(AddToProfileOutcome.CopiedIntoDesktop, itemKey,
            targetIsActive
                ? $"« {fileName} » ajouté au profil « {target.Name} » : visible sur le bureau."
                : $"« {fileName} » ajouté au profil « {target.Name} » : visible au prochain basculement vers ce profil.");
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
