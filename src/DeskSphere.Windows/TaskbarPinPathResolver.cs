using System;
using System.Collections.Generic;
using System.IO;
using DeskSphere.Core;

namespace DeskSphere.Windows;

/// <summary>
/// Résout une source d'épinglage de barre des tâches vers un chemin STABLE.
///
/// Bug corrigé : les profils stockaient le chemin du .lnk DANS
/// <c>%APPDATA%\...\User Pinned\TaskBar</c>. Or unpin (autre profil, ou Windows lui-même)
/// SUPPRIME ce fichier : au prochain pin, Pin-Taskbar répondait
/// « [!] Not found : …User Pinned\TaskBar\SaaSFlexiHub.lnk » puis
/// « No items could be resolved -- aborting » (exit 2), et la bascule/cochage échouait.
///
/// Stratégie, dans l'ordre :
///  1. même nom de fichier dans le menu Démarrer (utilisateur puis machine, récursif) —
///     le raccourci d'origine, avec ses arguments/icône/AUMID intacts ;
///  2. copie possédée par DeskSphere sous %LOCALAPPDATA%\DeskSphere\TaskbarPins —
///     survit aux unpin puisque Windows ne touche jamais ce dossier ;
///  3. sinon le chemin d'origine (Pin-Taskbar échouera proprement, en « Not found »).
/// </summary>
public static class TaskbarPinPathResolver
{
    /// <summary>Dossier des copies de raccourcis possédées par DeskSphere.</summary>
    public static string OwnedCopiesDir => Path.Combine(DeskPaths.Root, "TaskbarPins");

    /// <summary>Dossier des raccourcis épinglés de l'utilisateur courant.</summary>
    public static string UserPinnedTaskBarFolder() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");

    /// <summary>Vrai quand le chemin désigne un fichier .lnk VOLATILE de User Pinned\TaskBar.</summary>
    public static bool IsVolatilePinnedShortcut(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (!string.Equals(Path.GetExtension(path), ".lnk", StringComparison.OrdinalIgnoreCase)) return false;
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path))?.TrimEnd('\\', '/');
        return string.Equals(dir, UserPinnedTaskBarFolder().TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Vrai quand le chemin désigne une copie possédée DeskSphere (%LOCALAPPDATA%\DeskSphere\TaskbarPins\*.lnk).</summary>
    private static bool IsOwnedCopyPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (!string.Equals(Path.GetExtension(path), ".lnk", StringComparison.OrdinalIgnoreCase)) return false;
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path))?.TrimEnd('\\', '/');
        return string.Equals(dir, OwnedCopiesDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Source stable à STOCKER dans un profil. Ne touche pas aux exe/msc/cpl/dossiers,
    /// AUMID, noms nus ni jokers (Pin-Taskbar les résout lui-même) : seul un .lnk de
    /// User Pinned est remplacé (menu Démarrer, sinon copie possédée).
    /// Une copie possédée est aussi re-canonicalisée vers le menu Démarrer quand un
    /// raccourci du même nom y existe (ex. Gemini : copie possédée stockée en profil
    /// ET raccourci Start Menu résolu depuis User Pinned = deux lignes en doublon).
    /// </summary>
    public static string ResolveStableSource(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        if (path.Contains('*') || path.Contains('?')) return path;
        if (!IsVolatilePinnedShortcut(path))
        {
            if (IsOwnedCopyPath(path))
            {
                string? stableOwned = FindStableShortcut(Path.GetFileName(path));
                if (stableOwned is not null &&
                    !string.Equals(stableOwned, path, StringComparison.OrdinalIgnoreCase))
                    return stableOwned;
            }
            return path;
        }

        string fileName = Path.GetFileName(path);
        string? stable = FindStableShortcut(fileName);
        if (stable is not null) return stable;

        // Déjà possédé d'une session précédente ?
        string owned = Path.Combine(OwnedCopiesDir, fileName);
        if (File.Exists(owned)) return owned;

        // Encore présent : on en prend la copie possédée AVANT qu'un unpin ne le supprime.
        if (File.Exists(path)) return EnsureOwnedCopy(path);

        return path; // introuvable partout : Pin-Taskbar dira « Not found », nettement.
    }

    /// <summary>
    /// Source à PASSER à Pin-Taskbar pour un pin : identique à ResolveStableSource,
    /// mais appliquée aussi quand le fichier stocké a déjà disparu.
    /// Les noms nus (sans séparateur) sont laissés tels quels : le script les
    /// résout lui-même comme applications installées.
    /// </summary>
    public static string ResolveForPin(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        if (path.Contains('*') || path.Contains('?')) return path;
        if (!path.Contains('\\') && !path.Contains('/')) return path; // nom nu / AUMID
        if (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) return path;

        if (IsVolatilePinnedShortcut(path)) return ResolveStableSource(path);
        if (File.Exists(path) || Directory.Exists(path)) return path;

        // Chemin stocké disparu (cas des anciens profils) : même nom ailleurs ?
        if (string.Equals(Path.GetExtension(path), ".lnk", StringComparison.OrdinalIgnoreCase))
        {
            string fileName = Path.GetFileName(path);
            string? stable = FindStableShortcut(fileName);
            if (stable is not null) return stable;
            string owned = Path.Combine(OwnedCopiesDir, fileName);
            if (File.Exists(owned)) return owned;
        }
        return path;
    }

    /// <summary>Cherche un .lnk du même nom dans le menu Démarrer (utilisateur, machine), le Bureau et Quick Launch.</summary>
    public static string? FindStableShortcut(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;

        var roots = new List<(string Dir, bool Recursive)>();
        void Add(SpecialFolderKind folder, bool recursive)
        {
            string? dir = folder switch
            {
                SpecialFolderKind.StartMenu => Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                SpecialFolderKind.CommonStartMenu => Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                SpecialFolderKind.DesktopDirectory => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                SpecialFolderKind.CommonDesktopDirectory => Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(dir)) roots.Add((dir, recursive));
        }
        Add(SpecialFolderKind.StartMenu, true);
        Add(SpecialFolderKind.CommonStartMenu, true);
        Add(SpecialFolderKind.DesktopDirectory, false);
        Add(SpecialFolderKind.CommonDesktopDirectory, false);
        // Quick Launch (parent de User Pinned) : Brave.lnk, Google Chrome.lnk…
        string quickLaunch = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Internet Explorer\Quick Launch");
        roots.Add((quickLaunch, false));

        foreach (var (dir, recursive) in roots)
        {
            string? found = FindInDirectory(dir, fileName, recursive);
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>
    /// Parcours manuel (volontairement PAS Directory.GetFiles AllDirectories) : le menu
    /// Démarrer contient une jonction localisée « Programmes » sur laquelle l'énumération
    /// récursive lève UnauthorizedAccessException et AVORTE toute la recherche du dossier.
    /// Ici, dossiers inaccessibles et points de réanalyse (jonctions) sont simplement ignorés.
    /// </summary>
    private static string? FindInDirectory(string rootDir, string fileName, bool recursive)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) return null;

        var pending = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Push(rootDir);
        while (pending.Count > 0)
        {
            string dir = pending.Pop();
            if (!visited.Add(Path.GetFullPath(dir))) continue;

            string[] files;
            try { files = Directory.GetFiles(dir, fileName); }
            catch (Exception ex)
            {
                FileLog.Write("taskbarpins", $"Recherche de raccourci stable « {fileName} » : dossier ignoré {dir} ({ex.Message})");
                continue;
            }
            foreach (string candidate in files)
            {
                // GetFiles avec un nom sans joker est déjà un casse-insensible approximatif ;
                // on re-vérifie le nom exact pour écarter les quasi-homonymes.
                if (string.Equals(Path.GetFileName(candidate), fileName, StringComparison.OrdinalIgnoreCase))
                    return candidate;
            }

            if (!recursive) continue;
            string[] subDirs;
            try { subDirs = Directory.GetDirectories(dir); }
            catch (Exception ex)
            {
                FileLog.Write("taskbarpins", $"Recherche de raccourci stable « {fileName} » : sous-dossiers ignorés dans {dir} ({ex.Message})");
                continue;
            }
            foreach (string subDir in subDirs)
            {
                try
                {
                    if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }
                pending.Push(subDir);
            }
        }
        return null;
    }

    /// <summary>Copie le raccourci dans le dossier possédé par DeskSphere et retourne le chemin de la copie.</summary>
    public static string EnsureOwnedCopy(string lnkPath)
    {
        try
        {
            Directory.CreateDirectory(OwnedCopiesDir);
            string dest = Path.Combine(OwnedCopiesDir, Path.GetFileName(lnkPath));
            bool needsCopy = !File.Exists(dest)
                || new FileInfo(dest).Length != new FileInfo(lnkPath).Length
                || File.GetLastWriteTimeUtc(lnkPath) > File.GetLastWriteTimeUtc(dest);
            if (needsCopy) File.Copy(lnkPath, dest, overwrite: true);
            return dest;
        }
        catch (Exception ex)
        {
            FileLog.Write("taskbarpins", $"Copie possédée de « {lnkPath} » échouée : {ex.Message}");
            return lnkPath;
        }
    }

    private enum SpecialFolderKind { StartMenu, CommonStartMenu, DesktopDirectory, CommonDesktopDirectory }
}
