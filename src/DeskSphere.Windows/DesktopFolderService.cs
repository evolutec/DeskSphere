using Microsoft.Win32;
using System.Runtime.InteropServices;
using DeskSphere.Core;

namespace DeskSphere.Windows;

/// <summary>
/// Accès au dossier Bureau via HKCU User Shell Folders.
/// Modèle actuel (vérifié build 26300) : Explorer ne re-résout PAS ce dossier après
/// changement de registre sans redémarrage — la redirection par profil est donc abandonnée.
/// Le registre reste sur le dossier d'origine ; la visibilité des icônes se fait par staging
/// de fichiers dans ce dossier affiché (voir IconVisibilityService). La redirection ne sert
/// plus qu'à RÉPARER un état legacy (registre pointant sur un dossier de profil DeskSphere).
/// Garde-fou OneDrive KFM conservé pour toute écriture du registre.
/// </summary>
public sealed class DesktopFolderService
{
    private const string UserShellFolders =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders";
    private const string ShellFolders =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint eventId, uint flags, string? item1, IntPtr item2);

    private const uint ShcneUpdatedir = 0x00001000;
    private const uint ShcnfPath = 0x0005;
    private const uint ShcnfFlush = 0x1000;

    public string? GetCurrentDesktopFolder()
    {
        using var key = Registry.CurrentUser.OpenSubKey(UserShellFolders);
        var raw = key?.GetValue("Desktop") as string;
        return string.IsNullOrWhiteSpace(raw) ? null : Environment.ExpandEnvironmentVariables(raw);
    }

    /// <summary>Vrai si le dossier Bureau est géré par OneDrive Known Folder Move.</summary>
    public bool IsOneDriveManaged()
    {
        foreach (var path in new[] { UserShellFolders, ShellFolders })
        {
            using var key = Registry.CurrentUser.OpenSubKey(path);
            var raw = key?.GetValue("Desktop") as string;
            if (raw is null) continue;
            var expanded = Environment.ExpandEnvironmentVariables(raw);
            if (expanded.Contains(@"\OneDrive\", StringComparison.OrdinalIgnoreCase) ||
                expanded.Contains(@"\OneDrive -", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Redirige le dossier Bureau. Retourne false (sans rien écrire) si OneDrive KFM
    /// est actif et que force=false. Après écriture, broadcast SHChangeNotify ;
    /// Explorer peut exiger une actualisation du bureau pour repointer son namespace
    /// (limitation documentée : le nouveau contenu apparaît, un redémarrage Explorer
    /// peut être nécessaire selon les builds).
    /// </summary>
    public bool TrySetDesktopFolder(string folderPath, bool force)
    {
        Directory.CreateDirectory(folderPath);
        if (IsOneDriveManaged() && !force)
        {
            FileLog.Write("folder", $"Redirection refusée : Bureau sous OneDrive KFM (voulu: {folderPath})");
            return false;
        }

        using var key = Registry.CurrentUser.OpenSubKey(UserShellFolders, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(UserShellFolders, writable: true);
        if (key is null) return false;
        key.SetValue("Desktop", folderPath, RegistryValueKind.ExpandString);
        RefreshDesktopView(folderPath);
        return true;
    }

    /// <summary>Notifie Explorer de recharger le dossier Bureau (après staging d'icônes sans changement de redirection).</summary>
    public void RefreshDesktopView(string folderPath)
    {
        SHChangeNotify(ShcneUpdatedir, ShcnfPath | ShcnfFlush, folderPath, IntPtr.Zero);
    }

    /// <summary>Vrai si le chemin est un dossier de profil DeskSphere (héritage de l'ancien modèle par redirection).</summary>
    public static bool IsDeskSphereProfileFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string desktopsRoot = DeskPaths.DesktopsDir;
        string full;
        try { full = Path.GetFullPath(path); } catch { return false; }
        return full.StartsWith(desktopsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Redémarre Explorer (le shell se relance tout seul, vérifié en réel).
    /// Nécessaire uniquement pour la réparation d'état hérité (le staging courant
    /// ne change plus le dossier du registre, donc n'exige aucun redémarrage).
    /// </summary>
    public static void RestartExplorer()
    {
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("explorer"))
        {
            try { process.Kill(); } catch { /* déjà terminé */ }
        }
        Thread.Sleep(1200);
        if (System.Diagnostics.Process.GetProcessesByName("explorer").Length == 0)
            System.Diagnostics.Process.Start("explorer.exe");
    }
}
