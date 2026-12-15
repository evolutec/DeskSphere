using System.Globalization;
using System.Text;

namespace DeskSphere.Core;

/// <summary>Chemins de stockage sous %LOCALAPPDATA%\DeskSphere (jamais dans un dossier synchronisé OneDrive).</summary>
public static class DeskPaths
{
    public static string Root =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeskSphere");

    public static string DatabaseDir => Path.Combine(Root, "Database");
    public static string ConfigDb => Path.Combine(DatabaseDir, "config.db");
    public static string DesktopsDir => Path.Combine(Root, "Desktops");
    public static string WallpapersDir => Path.Combine(Root, "Wallpapers");
    public static string LogsDir => Path.Combine(Root, "Logs");
    public static string WidgetsDir => Path.Combine(Root, "Widgets");
    /// <summary>Copies possédées des raccourcis épinglés à la barre des tâches (survivent aux unpin Windows).</summary>
    public static string TaskbarPinsDir => Path.Combine(Root, "TaskbarPins");

    public static string DesktopFolderForSlug(string slug) => Path.Combine(DesktopsDir, slug);

    public static string HiddenIconsDir => Path.Combine(Root, "HiddenIcons");

    /// <summary>Icônes cachées du profil (fichiers déplacés hors du bureau réel par IconVisibilityService).</summary>
    public static string HiddenIconsFolderForSlug(string slug) => Path.Combine(HiddenIconsDir, slug);

    /// <summary>
    /// Renomme les dossiers d'un profil après changement de slug (nom du profil modifié) :
    /// Desktops\{oldSlug} et HiddenIcons\{oldSlug} sous <paramref name="root"/>.
    /// Dossiers absents = ignorés. Destination déjà présente = InvalidOperationException
    /// (l'appelant déduplique le slug avant). Même volume : Directory.Move est atomique.
    /// </summary>
    public static void RenameSlugFolders(string root, string oldSlug, string newSlug)
    {
        if (string.Equals(oldSlug, newSlug, StringComparison.OrdinalIgnoreCase)) return;
        // Pré-vérification de TOUTES les destinations avant le moindre déplacement :
        // un échec au second dossier ne doit pas laisser le premier déjà renommé
        // (état incohérent qui rendait toute tentative suivante impossible).
        var moves = new List<(string From, string To)>();
        foreach (string parent in new[] { "Desktops", "HiddenIcons" })
        {
            string from = Path.Combine(root, parent, oldSlug);
            string to = Path.Combine(root, parent, newSlug);
            if (!Directory.Exists(from)) continue;
            if (Directory.Exists(to))
                throw new InvalidOperationException($"Le dossier existe déjà : {to}");
            moves.Add((from, to));
        }
        foreach (var (from, to) in moves)
            Directory.Move(from, to);
    }

    public static void EnsureCreated()
    {
        foreach (var d in new[] { Root, DatabaseDir, DesktopsDir, HiddenIconsDir, WallpapersDir, LogsDir, WidgetsDir, TaskbarPinsDir })
            Directory.CreateDirectory(d);
    }

    /// <summary>
    /// Slug ASCII stable : minuscules, sans accents, séparateurs '-'.
    /// "Développement IA" -> "developpement-ia". Vide -> "bureau".
    /// </summary>
    public static string Slugify(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "bureau";
        var decomposed = name.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        bool lastWasDash = true; // évite un '-' initial
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                lastWasDash = false;
            }
            else if (!lastWasDash)
            {
                sb.Append('-');
                lastWasDash = true;
            }
        }
        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "bureau" : slug;
    }
}
