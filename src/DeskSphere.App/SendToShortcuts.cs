using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using DeskSphere.Core;

namespace DeskSphere.App;

/// <summary>
/// Raccourcis « Envoyer vers » (shell:sendto) par profil :
///   %APPDATA%\Microsoft\Windows\SendTo\DeskSphere - Ajouter au profil N (Nom).lnk
///   → DeskSphere.App.exe --add-to-profile "&lt;ProfileId&gt;" "%1"
/// Aucune extension shell : le clic droit Explorer propose « Envoyer vers » natif,
/// l'ajout est exécuté par l'agent (instance en cours via pipe, sinon démarrage à froid masqué).
/// Sync() régénère tout le lot à chaque changement de profils (création/renommage/suppression).
/// </summary>
public static class SendToShortcuts
{
    private const string FrenchPrefix = "DeskSphere - Ajouter au profil";
    private const string EnglishPrefix = "DeskSphere - Add to Profile";

    /// <summary>Dossier SendTo de l'utilisateur courant.</summary>
    public static string FolderPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Microsoft\Windows\SendTo");

    /// <summary>
    /// Chemin de l'exécutable DeskSphere.App.exe : l'assembly courant est un .dll quand l'app
    /// est lancée via « dotnet run » (tâche VS Code run) — le .exe voisin est la vraie cible du raccourci.
    /// </summary>
    public static string ExecutablePath
    {
        get
        {
            try
            {
                string? location = typeof(SendToShortcuts).Assembly.Location;
                if (!string.IsNullOrWhiteSpace(location))
                {
                    string exe = location.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                        ? Path.ChangeExtension(location, ".exe")
                        : location;
                    if (File.Exists(exe)) return exe;
                }
            }
            catch { /* repli ci-dessous */ }
            return Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "DeskSphere.App.exe");
        }
    }

    /// <summary>Régénère les raccourcis SendTo à partir des profils fournis (ordre = ordre d'affichage).</summary>
    public static void Sync(IReadOnlyList<DesktopProfile> profiles, string exePath)
    {
        try
        {
            Directory.CreateDirectory(FolderPath);
            RemoveAll();

            var workingDir = Path.GetDirectoryName(exePath);
            for (int i = 0; i < profiles.Count; i++)
            {
                var profile = profiles[i];
                string displayName = SanitizeFileName(profile.Name);
                if (displayName.Length > 28) displayName = displayName.Substring(0, 28).Trim();
                string shortcutPath = Path.Combine(FolderPath,
                    $"{FrenchPrefix} {i + 1} ({displayName}).lnk");
                string arguments = $"{AddToProfileArgs.Switch} \"{profile.Id}\" \"%1\"";
                CreateShortcut(shortcutPath, exePath, arguments, workingDir,
                    $"DeskSphere — ajouter l'élément sélectionné au profil « {profile.Name} »");
            }
            FileLog.Write("sendto", $"Raccourcis « Envoyer vers » synchronisés : {profiles.Count} profil(s)");
        }
        catch (Exception ex)
        {
            FileLog.Write("sendto", $"Synchronisation des raccourcis « Envoyer vers » échouée : {ex.Message}");
        }
    }

    /// <summary>Supprime tous les raccourcis SendTo DeskSphere précédemment générés.</summary>
    public static void RemoveAll()
    {
        try
        {
            if (!Directory.Exists(FolderPath)) return;
            foreach (string file in Directory.EnumerateFiles(FolderPath, "*.lnk"))
            {
                string name = Path.GetFileName(file);
                if (name.StartsWith(FrenchPrefix, StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(EnglishPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(file); } catch { /* raccourci verrouillé : ignoré */ }
                }
            }
        }
        catch (Exception ex)
        {
            FileLog.Write("sendto", $"Nettoyage des raccourcis « Envoyer vers » échoué : {ex.Message}");
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '-';
        string cleaned = new string(chars).Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "profil" : cleaned;
    }

    // ---------- Création de raccourci .lnk via WScript.Shell (IDispatch) ----------
    // L'interop directe IShellLinkW/IPersistFile a été abandonnée après tests réels :
    // sous .NET Core, les offsets de vtable de ces interfaces héritées partaient dans le
    // mauvais slot (access violation au démarrage, Save sans fichier) — la liaison tardive
    // IDispatch de WScript.Shell est déterministe et livrée avec Windows.

    private static void CreateShortcut(string shortcutPath, string targetPath, string arguments, string? workingDirectory, string description)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("WScript.Shell indisponible sur ce système.");
        object shell = Activator.CreateInstance(shellType)
            ?? throw new InvalidOperationException("WScript.Shell : création impossible.");
        object? shortcut = null;
        try
        {
            shortcut = shellType.InvokeMember(
                "CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { shortcutPath })
                ?? throw new InvalidOperationException("WScript.Shell.CreateShortcut a retourné null.");
            SetProperty(shortcut, "TargetPath", targetPath);
            SetProperty(shortcut, "Arguments", arguments);
            if (!string.IsNullOrWhiteSpace(workingDirectory))
                SetProperty(shortcut, "WorkingDirectory", workingDirectory);
            SetProperty(shortcut, "Description", description);
            SetProperty(shortcut, "IconLocation", $"{targetPath},0");
            InvokeMethod(shortcut, "Save");
        }
        finally
        {
            ReleaseCom(shortcut);
            ReleaseCom(shell);
        }
    }

    private static void SetProperty(object target, string name, string value) =>
        target.GetType().InvokeMember(name, System.Reflection.BindingFlags.SetProperty, null, target, new object[] { value });

    private static void InvokeMethod(object target, string name) =>
        target.GetType().InvokeMember(name, System.Reflection.BindingFlags.InvokeMethod, null, target, null);

    private static void ReleaseCom(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            try { Marshal.ReleaseComObject(comObject); } catch (ArgumentException) { /* déjà libéré */ }
        }
    }
}
