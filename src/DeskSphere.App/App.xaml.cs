using System;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using DeskSphere.Core;

namespace DeskSphere.App;

/// <summary>
/// Point d'entrée de l'agent de session.
/// - Instance unique par session utilisateur (mutex Local\DeskSphere.Agent.{sid}).
/// - Fermer la fenêtre = masquer dans le tray ; quitter passe par le tray.
/// - L'agent tourne sans admin ; aucune élévation ici.
/// - ShutdownMode = OnExplicitShutdown : le processus reste vivant même sans fenêtre visible
///   (comportement agent en tray). L'extinction ne se fait que via Application.Current.Shutdown().
/// </summary>
public partial class App : Application
{
    public static bool ForceExit { get; set; }
    private Mutex? _singleInstance;
    private readonly DispatcherTimer _heartbeatTimer = new() { Interval = TimeSpan.FromSeconds(30) };

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // L'application reste vivante même sans fenêtre visible (comportement agent en tray).
        // On ne s'arrête que sur Application.Current.Shutdown() explicite.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // Capturer les exceptions non gérées pour les journaliser avant tout crash.
        Dispatcher.UnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;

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

        // Heartbeat : log toutes les 30s pour tracer la survie du processus.
        _heartbeatTimer.Tick += (_, _) => FileLog.Write("heartbeat", "Processus encore en vie");
        _heartbeatTimer.Start();

        // Logger la fin du processus, quelles qu'en soient les causes.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => FileLog.Write("agent", "ProcessExit — fin du processus");
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        FileLog.Write("fatal", $"Exception Dispatcher non gérée : {e.Exception}");
        e.Handled = true;
    }

    private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        FileLog.Write("fatal", $"Exception AppDomain non gérée : {e.ExceptionObject}");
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
