namespace DeskSphere.Core;

/// <summary>Origine d'une icône du bureau : dossier de l'utilisateur (déplaçable) ou Bureau public (protégé).</summary>
public enum DesktopItemKind
{
    User,
    Public,
}

/// <summary>Entrée du catalogue des icônes connues du bureau (union balayée sur tous les dossiers de profils).</summary>
public sealed record DesktopCatalogItem(string ItemKey, string FileName, DesktopItemKind Kind);

public enum IconSyncAction
{
    /// <summary>Déjà au bon endroit.</summary>
    None,
    /// <summary>Visible mais rangée dans le stash du profil : la remettre dans le dossier du profil.</summary>
    MoveFromStash,
    /// <summary>Visible et absente : déplacer depuis une source externe (stash d'un autre profil, ou fichier réel externe à rapatrier dans le dossier affiché).</summary>
    MoveFromExternal,
    /// <summary>Visible et absente du profil : copier le raccourci depuis une source externe (dossier d'origine/autre profil).</summary>
    CopyLinkFromExternal,
    /// <summary>Cachée mais présente dans le dossier du profil : la ranger dans le stash.</summary>
    MoveToStash,
    /// <summary>Visible, absente partout où on peut la restaurer (fichier réel non copié par sécurité) : signalée, pas d'action.</summary>
    Unavailable,
}

/// <summary>
/// Planificateur pur de la visibilité des icônes (testable sans Windows ni système de fichiers).
/// Règles : visible par défaut ; seuls les raccourcis (.lnk/.url) sont copiés depuis l'extérieur,
/// les fichiers/dossiers réels ne sont déplacés que depuis/vers le stash du profil lui-même.
/// </summary>
public static class IconVisibilityPlanner
{
    public static string KeyFor(DesktopItemKind kind, string fileName) =>
        $"{(kind == DesktopItemKind.User ? "u" : "p")}:{fileName.ToLowerInvariant()}";

    public static bool IsLinkFile(string fileName) =>
        fileName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".url", StringComparison.OrdinalIgnoreCase);

    public sealed record PlannedAction(DesktopCatalogItem Item, IconSyncAction Action);

    /// <param name="visibility">ItemKey -> visible. Absent = visible (défaut).</param>
    /// <param name="presentInProfileFolder">ItemKeys (kind=User) présents dans le dossier du profil.</param>
    /// <param name="presentInStash">ItemKeys présents dans le stash du profil.</param>
    /// <param name="externalSourceAvailable">ItemKey -> présent dans une source externe (dossier d'origine, autres profils, stashs).</param>
    /// <param name="externalStashKeys">Sous-ensemble des sources externes situé dans un stash : déplacement direct, tout type de fichier.</param>
    public static IReadOnlyList<PlannedAction> Plan(
        IEnumerable<DesktopCatalogItem> catalog,
        IReadOnlyDictionary<string, bool> visibility,
        IReadOnlySet<string> presentInProfileFolder,
        IReadOnlySet<string> presentInStash,
        IReadOnlyDictionary<string, bool> externalSourceAvailable,
        IReadOnlySet<string>? externalStashKeys = null)
    {
        var actions = new List<PlannedAction>();
        foreach (var item in catalog)
        {
            if (item.Kind != DesktopItemKind.User)
                continue; // Bureau public : jamais déplacé (protégé, partagé entre utilisateurs).

            bool visible = !visibility.TryGetValue(item.ItemKey, out bool v) || v;
            bool inFolder = presentInProfileFolder.Contains(item.ItemKey);
            bool inStash = presentInStash.Contains(item.ItemKey);

            IconSyncAction action;
            if (visible)
            {
                bool hasExternal = externalSourceAvailable.TryGetValue(item.ItemKey, out bool ext) && ext;
                if (inFolder) action = IconSyncAction.None;
                else if (inStash) action = IconSyncAction.MoveFromStash;
                else if (hasExternal && externalStashKeys is not null && externalStashKeys.Contains(item.ItemKey))
                    action = IconSyncAction.MoveFromExternal;
                else if (hasExternal && IsLinkFile(item.FileName))
                    action = IconSyncAction.CopyLinkFromExternal;
                else if (hasExternal)
                    action = IconSyncAction.MoveFromExternal; // fichier réel externe : le rapatrier (déplacer) dans le dossier affiché
                else action = IconSyncAction.Unavailable;
            }
            else
            {
                action = inFolder ? IconSyncAction.MoveToStash : IconSyncAction.None;
            }
            actions.Add(new PlannedAction(item, action));
        }
        return actions;
    }
}
