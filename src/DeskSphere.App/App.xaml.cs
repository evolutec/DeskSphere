using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using DeskSphere.App.Localization;
using DeskSphere.Core;
using DeskSphere.Core.Configuration;
using DeskSphere.Core.DependencyInjection;
using DeskSphere.Core.Localization;
using DeskSphere.Windows.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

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

    /// <summary>Conteneur DI de l'agent (1.3), construit dans OnStartup avant la fenêtre principale (StartupUri).</summary>
    public static IServiceProvider? Services { get; private set; }

    /// <summary>Réglages applicatifs (1.2, appsettings.json), résolus depuis le conteneur.</summary>
    public static DeskSphereOptions? Options { get; private set; }

    /// <summary>Demande --add-to-profile reçue au lancement de CETTE instance (raccourcis « Envoyer vers ») :
    /// traitée par MainWindow après construction, fenêtre masquée ensuite (confirmer en bulle tray).</summary>
    public static AddToProfileRequest? PendingAddToProfileRequest { get; private set; }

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

        // Raccourcis « Envoyer vers » : --add-to-profile <id> "%1". Si une instance tourne déjà,
        // la demande lui est transmise par pipe (pas de MessageBox « déjà en cours » gênante) ;
        // sinon cette instance la traitera via PendingAddToProfileRequest (MainWindow).
        bool hasAddRequest = AddToProfileArgs.TryParse(e.Args, out var addRequest);
        if (hasAddRequest) PendingAddToProfileRequest = addRequest;

        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? "unknown";
        _singleInstance = new Mutex(initiallyOwned: true, $"Local\\DeskSphere.Agent.{sid}", out bool createdNew);
        if (!createdNew)
        {
            if (addRequest is not null)
            {
                FileLog.Write("sendto", $"Instance secondaire --add-to-profile : profil={addRequest.ProfileKey}, élément={addRequest.SourcePath}");
                if (AddToProfilePipe.TrySend(addRequest, out string? sentMessage, out string? sendError))
                {
                    FileLog.Write("sendto", $"Ajout transmis à l'instance en cours : {sentMessage}");
                }
                else
                {
                    FileLog.Write("sendto", $"Forward --add-to-profile échoué : {sendError}");
                    MessageBox.Show(Loc.Get("App_CannotContactRunning"), Loc.Get("App_Name"),
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
                Shutdown();
                return;
            }
            MessageBox.Show(Loc.Get("App_AlreadyRunning"), Loc.Get("App_Name"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DeskPaths.EnsureCreated();
        FileLog.Write("agent", $"Démarrage (build détecté différé à la fenêtre principale)");

        // DI unifiée (1.3) : DeskStore est paresseux — aucune base ouverte si l'instance
        // secondaire a déjà quitté ci-dessus. MainWindow résout ses services ici.
        var services = new ServiceCollection();
        services.AddDeskSphereCore();
        services.AddDeskSphereWindows();
        services.AddSingleton<AutomationRunner>();
        Services = services.BuildServiceProvider();
        Options = Services.GetRequiredService<DeskSphereOptions>();
        FileLog.Configure(Options.Logging.RetentionDays);

        // Langue d'interface : préférence META (durable) > options Ui.Language > culture Windows.
        // Appliquée avant l'affichage de MainWindow (StartupUri) pour que la langue soit immédiate.
        var store = Services.GetRequiredService<DeskStore>();
        var storedLang = store.GetMeta("ui.language");
        Loc.SetLanguage(AppCulture.Resolve(storedLang, Options.Ui.Language));
        Loc.LanguageChanged += (_, _) =>
        {
            store.SetMeta("ui.language", Loc.Current);
        };

        // Profils d'exemple demandés à l'installation (marqueur seed-profiles.txt
        // déposé par l'installateur) : créés une seule fois, si aucun profil n'existe.
        SeedSampleProfiles(store);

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

    /// <summary>
    /// Crée les profils d'exemple (Développement, Travail, Personnel — noms localisés)
    /// si l'installateur a déposé le marqueur seed-profiles.txt et qu'aucun profil
    /// n'existe encore. Le marqueur est supprimé dans tous les cas (une seule fois).
    /// Entièrement protégé : un échec ne doit jamais empêcher le démarrage.
    /// </summary>
    private static void SeedSampleProfiles(DeskStore store)
    {
        try
        {
            string marker = Path.Combine(DeskPaths.Root, "seed-profiles.txt");
            if (!File.Exists(marker)) return;

            try
            {
                if (store.ListProfiles().Count == 0)
                {
                    string[] names =
                    {
                        Loc.Get("Profile_SeedDev"),
                        Loc.Get("Profile_SeedWork"),
                        Loc.Get("Profile_SeedPersonal"),
                    };
                    int order = 0;
                    foreach (string name in names)
                    {
                        string baseSlug = DeskPaths.Slugify(name);
                        string candidate = baseSlug;
                        int n = 2;
                        while (store.GetProfile(candidate) is not null)
                            candidate = $"{baseSlug}-{n++}";

                        var profile = new DesktopProfile
                        {
                            Name = name,
                            Slug = candidate,
                            DesktopFolderPath = DeskPaths.DesktopFolderForSlug(candidate),
                            SortOrder = order++,
                        };
                        Directory.CreateDirectory(profile.DesktopFolderPath);
                        store.UpsertProfile(profile);
                    }

                    FileLog.Write("agent", "Profils d'exemple créés (marqueur d'installation)");
                }
            }
            finally
            {
                File.Delete(marker);
            }
        }
        catch (Exception ex)
        {
            FileLog.Write("agent", $"Profils d'exemple ignorés : {ex.Message}");
        }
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
            // Environment.ProcessPath : chemin réel de l'exe, y compris en publication single-file
            // (Assembly.Location y est vide). On réécrit toujours la valeur : après un déplacement
            // ou une réinstallation, l'ancien chemin de dev ne doit pas survivre au redémarrage.
            string exe = Environment.ProcessPath
                ?? System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? "";
            if (exe.Length > 0)
                key.SetValue("DeskSphere", $"\"{exe}\"");
        }
        catch { /* autorun best-effort : échec silencieux journalisé ailleurs si nécessaire */ }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        FileLog.Write("agent", "Arrêt de l'agent");
        try { _singleInstance?.ReleaseMutex(); } catch { /* non détenu */ }
        _singleInstance?.Dispose();
        (Services as IDisposable)?.Dispose();
        base.OnExit(e);
    }
}
