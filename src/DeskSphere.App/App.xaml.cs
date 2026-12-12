using System;
using System.Threading;
using System.Windows;
using DeskSphere.Core;

namespace DeskSphere.App;

/// <summary>
/// Point d'entrée de l'agent de session.
/// - Instance unique par session utilisateur (mutex Local\DeskSphere.Agent.{sid}).
/// - Fermer la fenêtre = masquer dans le tray ; quitter passe par le tray.
/// - L'agent tourne sans admin ; aucune élévation ici.
/// </summary>
public partial class App : Application
{
    public static bool ForceExit { get; set; }
    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? "unknown";
        _singleInstance = new Mutex(initiallyOwned: true, $"Local\\DeskSphere.Agent.{sid}", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("DeskSphere est déjà en cours d'exécution (zone de notification).",
                "DeskSphere", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DeskPaths.EnsureCreated();
        FileLog.Write("agent", $"Démarrage (build détecté différé à la fenêtre principale)");

        // Autorun par utilisateur au premier lancement (HKCU, sans admin).
        EnableAutoStart();
    }

    private static void EnableAutoStart()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true)
                ?? Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key is null) return;
            string exe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? "";
            if (exe.Length > 0 && key.GetValue("DeskSphere") is null)
                key.SetValue("DeskSphere", $"\"{exe}\"");
        }
        catch { /* autorun best-effort : échec silencieux journalisé ailleurs si nécessaire */ }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        FileLog.Write("agent", "Arrêt de l'agent");
        try { _singleInstance?.ReleaseMutex(); } catch { /* non détenu */ }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
