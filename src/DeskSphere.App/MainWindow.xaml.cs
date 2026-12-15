using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DeskSphere.App.Localization;
using DeskSphere.Core;
using DeskSphere.Core.Localization;
using DeskSphere.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;

namespace DeskSphere.App;

public partial class MainWindow : Window
{
    private readonly DeskStore _store;
    private readonly VirtualDesktopService _virtualDesktops;
    private readonly IconLayoutService _icons;
    private readonly IconVisibilityService _iconVisibility;
    private readonly DesktopFolderService _folders;
    private readonly AutomationRunner _runner;
    private readonly ITaskbarPinService _taskbarPinService;
    private readonly SwitchOrchestrator _orchestrator;
    private readonly TrayAgent _tray;
    private TitleBarMoverService? _titleBarMover;
    private AddToProfilePipeServer? _addToProfileServer;
    private bool _initializingIntegrations;
    private readonly DispatcherTimer _vdSyncTimer;
    private readonly DispatcherTimer _layoutCaptureTimer;
    // État capture continue (voir ContinuousLayoutCapture_Tick)
    private string? _contCaptureActiveId;
    private string? _contCaptureLastKey;
    private int _contCaptureStablePolls;
    private DateTime _contCaptureSuppressUntil = DateTime.MinValue;
    private DateTime _contCaptureNextProbeUtc = DateTime.MinValue;
    private DateTime _lastIconCatalogScanUtc = DateTime.MinValue;
    private bool _catalogPinsLoadQueued;
    private bool _contCaptureAutoWarned;
    private bool _contCaptureIncompleteWarned;
    private bool _updatingIconVisibility;
    private readonly System.Collections.Generic.List<IconCatalogViewModel> _iconVMs = new();
    private readonly System.Collections.Generic.List<TaskbarPinItemViewModel> _taskbarPinVMs = new();
    private bool _updatingTaskbarPins;
    private readonly System.Collections.Generic.Dictionary<string, System.Windows.Media.ImageSource?> _iconImageCache =
        new(StringComparer.OrdinalIgnoreCase);
    private Guid? _lastSeenVdId;
    /// <summary>GUID VD du profil au moment de son chargement dans l'écran. Si l'objet courant
    /// n'a pas été modifié depuis (== cette valeur), la base fait foi à l'enregistrement :
    /// évite d'écraser un lien créé entre-temps dans l'onglet Bureaux virtuels (bug réel observé).</summary>
    private Guid? _loadedVdGuid;
    private DesktopProfile? _selected;
    private string _currentTheme = "Dark";
    private string _currentBundle = "Classique";
    public ObservableCollection<WallpaperItem> AvailableWallpapers { get; } = new();

    // DwmSetWindowAttribute pour colorer la barre de titre (Windows 10 2004+ / 11)
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_BORDER_COLOR = 34;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref uint attrValue, int attrSize);


    public MainWindow()
    {
        InitializeComponent();

        // Gère le scroll de la souris dans l'onglet Icônes : route les événements
        // molette du ListBox vers le ScrollViewer parent, afin que le scroll fonctionne
        // partout dans l'onglet, pas seulement au bord des cartes.
        if (IconCatalogList != null)
        {
            IconCatalogList.PreviewMouseWheel += (s, e) =>
            {
                if (IconsScrollViewer == null) return;
                e.Handled = true;
                // e.Delta vaut ±120 par cran de molette ; on scrolle d'autant de lignes
                // que le paramètre système (typiquement 3 lignes/cran), comme le scroll natif.
                int notches = e.Delta / 120;
                if (notches == 0) notches = e.Delta > 0 ? 1 : -1;
                int steps = Math.Abs(notches) * Math.Max(1, System.Windows.SystemParameters.WheelScrollLines);
                for (int i = 0; i < steps; i++)
                {
                    if (notches > 0) IconsScrollViewer.LineUp();
                    else IconsScrollViewer.LineDown();
                }
            };
        }

        // Colore la barre de titre avec l'accent actuel
        ApplyWindowCaptionColor();

        // Icône haute résolution pour l'application (fenêtre + barre des tâches Windows) :
        // Resources\icon.png (même source que l'icône de zone de notification, cf. TrayAgent).
        // Le XAML reste en repli sur logo 192-192.png si ce chargement échoue.
        try
        {
            var uri = new Uri("pack://application:,,,/Resources/icon.png");
            var bmp = new BitmapImage(uri);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            this.Icon = bmp;
        }
        catch { /* garde l'icône définie dans le XAML */ }

        // Services résolus depuis le conteneur DI (1.3) ; repli new() si le conteneur est absent
        // (instanciation hors App.OnStartup, ex. aperçus/tests d'UI).
        var di = App.Services;
        _store = di?.GetService<DeskStore>() ?? new DeskStore();
        _virtualDesktops = di?.GetService<VirtualDesktopService>() ?? new VirtualDesktopService();
        _icons = di?.GetService<IconLayoutService>() ?? new IconLayoutService();
        _iconVisibility = di?.GetService<IconVisibilityService>() ?? new IconVisibilityService();
        _folders = di?.GetService<DesktopFolderService>() ?? new DesktopFolderService();
        _runner = di?.GetService<AutomationRunner>() ?? new AutomationRunner(_store);
        _taskbarPinService = di?.GetService<ITaskbarPinService>() ?? new TaskbarPinService();
        LoadAvailableWallpapers();
        WallpaperCatalog.ItemsSource = AvailableWallpapers;
        var appHandle = new WindowInteropHelper(this).EnsureHandle();
        _orchestrator = new SwitchOrchestrator(_store, _virtualDesktops, _runner, _taskbarPinService, appHandle);
        _runner.Orchestrator = _orchestrator;

        _tray = new TrayAgent(
            profiles: () => _store.ListProfiles(),
            switchTo: p => Dispatcher.Invoke(() =>
            {
                if (_orchestrator.SwitchTo(p)) SelectProfileBySlug(p.Slug);
            }),
            showWindow: () => Dispatcher.Invoke(() =>
            {
                Show();
                WindowState = WindowState.Normal;
                Activate();
                Topmost = true; Topmost = false;
            }),
            exitApp: () => Dispatcher.Invoke(() =>
            {
                App.ForceExit = true;
                Application.Current.Shutdown();
            }));

        // Synchro bidirectionnelle type WorkTop : si l'utilisateur change de bureau
        // virtuel Windows (Ctrl+Win+Flèches — raccourci système non interceptable),
        // le profil lié/positionnel est appliqué. Polling 200 ms du bureau courant
        // (appel COM interne léger, probing mis en cache) : latence ≤ 0,2 s, perçu
        // comme simultané, et détection au plus tôt pour la capture de sécurité du
        // profil sortant (écran pas encore retourné par Explorer) ; l'enregistrement
        // aux notifications internes reste une phase ultérieure. Le déclenchement
        // reste « sur changement de bureau » : appliquer un profil non lié via l'app
        // ne se fait pas combattre au tick suivant.
        _vdSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _vdSyncTimer.Tick += VirtualDesktopSync_Tick;
        _vdSyncTimer.Start();

        // Capture CONTINUE des positions (250 ms) : un arrangement déplacé à la souris est
        // persisté en ~0,5 s, sans dépendre d'une capture au moment de la
        // bascule — moment racé quand la bascule vient de Ctrl+Win+Flèches (Explorer a
        // déjà présenté la vue du bureau entrant). Débouncée (stable sur 2 ticks) et
        // suspendue pendant les restaurations et au moins 13 s après la bascule pour
        // éviter de sauvegarder un état transitoire d'Explorer.
        _layoutCaptureTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _layoutCaptureTimer.Tick += ContinuousLayoutCapture_Tick;
        _layoutCaptureTimer.Start();

        try
        {
            // État hérité (registre -> dossier de profil) : réparer AVANT tout staging,
            // sinon Explorer continuerait d'afficher l'ancien dossier résolu à la session.
            bool repaired = _orchestrator.RepairLegacyDesktopFolder();
            string? activeAtStart = ActiveProfileId();
            _iconVisibility.ScanCatalog(_store, activeAtStart);
            if (activeAtStart is not null)
            {
                var activeProfile = _store.GetProfile(activeAtStart);
                if (activeProfile is not null)
                {
                    // Positions actuelles = disposition du profil actif : on la mémorise
                    // avant staging, puis on la réapplique aux icônes restantes/restituées.
                    if (_store.LoadIconLayout(activeProfile.Id).Count == 0)
                        CaptureLayoutTo(activeProfile);
                    var sync = _iconVisibility.ReconcileProfile(_store, activeProfile);
                    string? displayed = _folders.GetCurrentDesktopFolder();
                    if (displayed is not null) _folders.RefreshDesktopView(displayed);
                    var layout = _store.LoadVisibleIconLayout(activeProfile.Id);
                    int placed = layout.Count > 0 ? _icons.Restore(layout) : 0;
                    if (layout.Count > 0 && placed != layout.Count) _orchestrator.BlockLayoutCapture();
                    if (repaired || sync.StagedShown > 0 || sync.StagedHidden > 0 || placed > 0)
                        FileLog.Write("icons", $"Démarrage : profil actif réconcilié ({sync.Detail}), positions {placed}/{layout.Count}");
                }
            }
        }
        catch (Exception ex) { FileLog.Write("icons", $"Initialisation icônes échouée : {ex.Message}"); }

        RefreshProfiles();
        if (ActiveProfileId() is { } activeId && _store.GetProfile(activeId) is { } selectedActiveProfile)
            SelectProfileBySlug(selectedActiveProfile.Slug);
        RefreshState();
        Loaded += (_, _) => RefreshState();

        // Initialisation des paramètres affichés (choix sauvegardé, défaut sombre / indigo)
        string savedTheme = _store.GetMeta("ui.theme") ?? App.Options?.Ui.Theme ?? "Dark";
        string savedAccent = _store.GetMeta("ui.accent") ?? App.Options?.Ui.Accent ?? "#6366F1";
        _currentTheme = savedTheme;

        ApplyTheme(savedTheme);
        ApplyAccentColor(savedAccent);
        UpdateThemeButtonStates(savedTheme);
        UpdateAccentButtonStates(savedAccent);

        // Langue : META (durable) > options > culture Windows
        string? savedLang = _store.GetMeta("ui.language");
        Loc.SetLanguage(AppCulture.Resolve(savedLang, App.Options?.Ui.Language));
        PopulateLanguagePanel();
        Loc.LanguageChanged += (_, _) =>
        {
            PopulateLanguagePanel();
            // Flux RTL pour l'arabe (déclenché pour tout changement de langue, clic ou démarrage).
            FlowDirection = Loc.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        };
        // Appliquer RTL au démarrage si l'arabe est déjà sélectionné
        FlowDirection = Loc.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

        string savedBundle = _store.GetMeta("ui.bundle") ?? App.Options?.Ui.Bundle ?? "Classique";
        _currentBundle = savedBundle;
        if (Bundles.ContainsKey(savedBundle)) ApplyBundle(savedBundle);
        UpdateBundleButtonStates(savedBundle);

        // Intégrations Windows : raccourcis « Envoyer vers » par profil + bouton de barre de titre.
        // Valeurs par défaut activées ; réglages dans l'onglet Paramètres.
        _initializingIntegrations = true;
        try
        {
            bool titleBarEnabled = (_store.GetMeta("ui.titleBarMover") ?? "1") != "0";
            TitleBarMoverCheck.IsChecked = titleBarEnabled;
            // Raccourcis « Envoyer vers » désactivés pour l'instant : on ne crée plus le lot.
            SyncSendToShortcuts();
            if (titleBarEnabled) StartTitleBarMover();
        }
        finally { _initializingIntegrations = false; }

        // Demandes --add-to-profile des instances secondaires (raccourcis « Envoyer vers ») :
        // exécutées sur ce thread UI, réponse renvoyée au lanceur par le serveur pipe.
        _addToProfileServer = new AddToProfilePipeServer(
            request => Dispatcher.Invoke(() => HandleAddToProfileRequest(request)));
        Closed += (_, _) =>
        {
            _titleBarMover?.Dispose();
            _titleBarMover = null;
            _addToProfileServer?.Dispose();
            _addToProfileServer = null;
        };

        // Lancement à froid depuis un raccourci « Envoyer vers » : traiter la demande puis
        // masquer la fenêtre (l'agent continue en tray, confirmation par bulle).
        if (App.PendingAddToProfileRequest is { } pendingAdd)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var outcome = HandleAddToProfileRequest(pendingAdd);
                FileLog.Write("sendto", outcome.Ok
                    ? $"Ajout au démarrage traité : {outcome.Message}"
                    : $"Ajout au démarrage échoué : {outcome.Message}");
                Hide();
            }), DispatcherPriority.Loaded);
        }
    }

    // ---------- Profils ----------

    private void RefreshProfiles()
    {
        string? selectedId = _selected?.Id;
        var profiles = _store.ListProfiles();
        ProfilesList.ItemsSource = profiles;
        if (profiles.Count > 0)
        {
            int selectedIndex = profiles.ToList().FindIndex(p => p.Id == selectedId);
            ProfilesList.SelectedIndex = selectedIndex >= 0 ? selectedIndex : 0;
        }
    }

    private void ProfilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selected = ProfilesList.SelectedItem as DesktopProfile;
        if (_selected is null)
        {
            ProfileNameBox.Text = ""; ProfileSlugBox.Text = "";
            WallpaperPathBox.Text = ""; DesktopFolderBox.Text = "";
            VirtualDesktopInfo.Text = "";
            RefreshWallpaperBadge();
            RefreshVirtualDesktopMapping();
            return;
        }
        ProfileNameBox.Text = _selected.Name;
        ProfileSlugBox.Text = _selected.Slug;
        WallpaperPathBox.Text = _selected.WallpaperPath ?? "";
        DesktopFolderBox.Text = _selected.DesktopFolderPath ?? DeskPaths.DesktopFolderForSlug(_selected.Slug);
        _loadedVdGuid = _selected?.VirtualDesktopGuid;
        RefreshVirtualDesktopInfo();
        QueueCatalogAndPinsLoad();
        RefreshWallpaperBadge();
        RefreshVirtualDesktopMapping();
    }

    /// <summary>
    /// Recharge catalogue d'icônes + épinglages barre des tâches en différé (Background),
    /// en fusionnant les demandes rapprochées : cliquer vite dans la sidebar ne relance
    /// pas N chargements synchrones qui bloquent le thread UI.
    /// </summary>
    private void QueueCatalogAndPinsLoad()
    {
        if (_catalogPinsLoadQueued) return;
        _catalogPinsLoadQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _catalogPinsLoadQueued = false;
            try { LoadIconCatalog(); }
            catch (Exception ex) { FileLog.Write("icons", $"Chargement différé du catalogue échoué : {ex.Message}"); }
            try { LoadTaskbarPins(); }
            catch (Exception ex) { FileLog.Write("taskbarpins", $"Chargement différé des épinglages échoué : {ex.Message}"); }
        }), DispatcherPriority.Background);
    }

    private void SwitchProfileFromList_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not DesktopProfile profile) return;
        ProfilesList.SelectedItem = profile;
        if (_orchestrator.SwitchTo(profile)) SelectProfileBySlug(profile.Slug);
    }

    private void DeleteProfileFromList_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not DesktopProfile profile) return;
        if (_store.ListProfiles().Count <= 1) return;
        PurgeProfile(profile);
        _selected = null;
        RefreshProfiles();
        ProfilesList.SelectedIndex = ProfilesList.Items.Count > 0 ? 0 : -1;
        SetStatus(Loc.Format("Status_ProfileDeletedForeverFormat", profile.Name));
    }

    private void RefreshVirtualDesktopInfo()
    {
        if (_selected?.VirtualDesktopGuid is not { } g)
        {
            VirtualDesktopInfo.Text = Loc.Get("VdInfo_NoneLinked");
            return;
        }
        string name = _virtualDesktops.TryGetDesktopName(g, out string? n) && !string.IsNullOrEmpty(n) ? Loc.Format("VdInfo_NameSuffixFormat", n) : "";
        VirtualDesktopInfo.Text = Loc.Format("VdInfo_LinkedFormat", name, g);
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e)
    {
        // Nettoie les résidus de profils supprimés précédemment (libère leurs slugs).
        _store.PurgeDeletedProfiles();

        string baseName = Loc.Get("Profile_NewName");
        string slug = DeskPaths.Slugify(baseName);
        string candidate = slug;
        int n = 2;
        while (_store.GetProfile(candidate) is not null)
            candidate = $"{slug}-{n++}";

        var profile = new DesktopProfile
        {
            Name = n == 2 && candidate == slug ? baseName : $"{baseName} {n - 1}",
            Slug = candidate,
            DesktopFolderPath = DeskPaths.DesktopFolderForSlug(candidate),
            SortOrder = _store.ListProfiles().Count,
        };
        Directory.CreateDirectory(profile.DesktopFolderPath);
        _store.UpsertProfile(profile);
        _store.Audit("profile.created", JsonSerializer.Serialize(new { profile.Id, profile.Slug }));
        RefreshProfiles();
        SyncSendToShortcuts();
        SelectProfileBySlug(candidate);
        SetStatus(Loc.Format("Status_ProfileCreatedFormat", profile.Name));
    }

    private void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) { SetStatus(Loc.Get("Status_SelectProfileToDelete")); return; }
        string name = _selected.Name;
        PurgeProfile(_selected);
        _selected = null;
        RefreshProfiles();
        ProfilesList.SelectedIndex = ProfilesList.Items.Count > 0 ? 0 : -1;
        SetStatus(Loc.Format("Status_ProfileDeletedForeverFormat", name));
    }

    /// <summary>Supprime définitivement un profil : libère le slug, supprime le dossier de données physique et efface l'enregistrement en base.</summary>
    private void PurgeProfile(DesktopProfile profile)
    {
        string? slug = profile.Slug;
        string? folder = profile.DesktopFolderPath;

        // Suppression définitive en base (supprime le profil + ses layouts d'icônes, libère le slug).
        _store.DeleteProfilePermanently(profile.Id);
        _store.Audit("profile.purged", JsonSerializer.Serialize(new { profile.Id, slug }));

        // Suppression du dossier de données physique s'il existe.
        if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                FileLog.Write("profile", $"Dossier de données supprimé : {folder}");
            }
            catch (Exception ex)
            {
                FileLog.Write("profile", $"Échec suppression dossier {folder} : {ex.Message}");
                SetStatus(Loc.Format("Status_ProfileDeletedFolderFailedFormat", ex.Message));
            }
        }
        // Les raccourcis « Envoyer vers » sont numérotés par position : régénérer le lot.
        SyncSendToShortcuts();
    }

    /// <summary>Aperçu en direct du slug dérivé du nom (le slug suit le nom : même nom → même slug).</summary>
    private void ProfileNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ProfileSlugBox.Text = DeskPaths.Slugify(ProfileNameBox.Text);
    }

    /// <summary>
    /// Slug déduit du nom, dédupliqué (-2, -3…) si un autre profil le porte déjà en base
    /// OU si un dossier résiduel (Desktops\ ou HiddenIcons\) existe déjà à ce slug :
    /// sinon le renommage de dossiers échouerait et le nom ne serait jamais enregistré.
    /// </summary>
    private string SlugForName(string name, string selfId, string selfSlug)
    {
        string candidate = DeskPaths.Slugify(name);
        string baseSlug = candidate;
        int n = 2;

        bool Taken(string slug)
        {
            var existing = _store.GetProfile(slug);
            if (existing is not null && existing.Id != selfId) return true;
            if (!string.Equals(slug, selfSlug, StringComparison.OrdinalIgnoreCase) &&
                (Directory.Exists(DeskPaths.DesktopFolderForSlug(slug)) ||
                 Directory.Exists(_iconVisibility.StashDirForSlug(slug))))
                return true;
            return false;
        }

        while (Taken(candidate))
            candidate = $"{baseSlug}-{n++}";
        return candidate;
    }

    private void SaveProfile_Click(object sender, RoutedEventArgs e) => _ = TrySaveProfile();

    /// <summary>Enregistre le profil depuis l'écran. Retourne false si l'enregistrement a échoué :
    /// les appelants (Appliquer, Lier un bureau) doivent alors ABANDONNER au lieu de basculer
    /// sur l'ancien profil — c'est ce qui « copiait » les icônes d'un profil mal renommé.</summary>
    private bool TrySaveProfile()
    {
        if (_selected is null) { SetStatus(Loc.Get("Status_SelectProfile")); return false; }
        if (string.IsNullOrWhiteSpace(ProfileNameBox.Text)) { SetStatus(Loc.Get("Status_EmptyName")); return false; }

        string newName = ProfileNameBox.Text.Trim();
        string newSlug = SlugForName(newName, _selected.Id, _selected.Slug);
        string oldSlug = _selected.Slug;
        bool slugChanged = !string.Equals(oldSlug, newSlug, StringComparison.OrdinalIgnoreCase);

        if (slugChanged)
        {
            // Le slug suit le nom : renommer aussi les dossiers du profil sur le disque.
            try { DeskPaths.RenameSlugFolders(DeskPaths.Root, oldSlug, newSlug); }
            catch (Exception ex)
            {
                FileLog.Write("profile", $"Renommage {_selected.Slug} -> {newSlug} refusé : {ex.Message}");
                SetStatus(Loc.Format("Status_ProfileFolderRenameFailedFormat", ex.Message));
                return false;
            }
            string oldComputed = DeskPaths.DesktopFolderForSlug(oldSlug);
            string newComputed = DeskPaths.DesktopFolderForSlug(newSlug);
            Directory.CreateDirectory(newComputed);
            if (string.Equals(_selected.DesktopFolderPath, oldComputed, StringComparison.OrdinalIgnoreCase))
                _selected.DesktopFolderPath = newComputed;
            DesktopFolderBox.Text = _selected.DesktopFolderPath ?? newComputed;
            _selected.Slug = newSlug;
        }

        _selected.Name = newName;
        _selected.WallpaperPath = string.IsNullOrWhiteSpace(WallpaperPathBox.Text) ? null : WallpaperPathBox.Text.Trim();
        _selected.DesktopFolderPath = string.IsNullOrWhiteSpace(DesktopFolderBox.Text) ? _selected.DesktopFolderPath : DesktopFolderBox.Text.Trim();
        _selected.SettingsJson = "{}"; // la redirection du dossier Bureau par profil est abandonnée (voir orchestrateur)

        // Anti-écrasement du lien VD : si le GUID n'a pas été touché sur cet objet depuis
        // son chargement, celui en base (onglet Bureaux virtuels) fait foi.
        var dbCurrent = _store.GetProfile(_selected.Id);
        if (dbCurrent is not null && _selected.VirtualDesktopGuid == _loadedVdGuid)
            _selected.VirtualDesktopGuid = dbCurrent.VirtualDesktopGuid;

        try { _store.UpsertProfile(_selected); }
        catch (Exception ex)
        {
            FileLog.Write("profile", $"Enregistrement du profil {_selected.Slug} échoué : {ex.Message}");
            SetStatus(Loc.Format("Status_ProfileSaveFailedFormat", ex.Message));
            return false;
        }
        _loadedVdGuid = _selected.VirtualDesktopGuid;
        _store.Audit("profile.saved", JsonSerializer.Serialize(new { _selected.Id, _selected.Slug, slugChanged }));
        // Le libellé des raccourcis « Envoyer vers » contient le nom du profil : resynchroniser.
        SyncSendToShortcuts();

        // Le registre Bureau ne pointe plus jamais sur un dossier de profil : le renommage
        // du stash HiddenIcons\{slug} (fait plus haut) suffit, le prochain staging utilisera
        // le nouveau slug. (Si un état legacy pointait encore sur l'ancien dossier, la
        // réparation au prochain switch/démarrage le remettra sur le dossier d'origine.)

        RefreshProfiles();
        SetStatus(slugChanged ? Loc.Format("Status_ProfileSavedRenamedSlugFormat", oldSlug, newSlug) : Loc.Get("Status_ProfileSaved"));
        return true;
    }

    private void SwitchProfile_Click(object sender, RoutedEventArgs e)
    {
        FileLog.Write("switch", $"Clic Basculer : _selected={_selected?.Name ?? "(null)"} (id={_selected?.Id ?? "(null)"})");
        if (_selected is null) { SetStatus(Loc.Get("Status_SelectProfileToApply")); return; }
        // Enregistre d'abord l'état courant de l'écran (nom/wallpaper) pour ne rien perdre.
        // Échec => on s'arrête : basculer sur l'ancien profil copierait ses icônes par-dessus.
        bool saved = TrySaveProfile();
        FileLog.Write("switch", $"TrySaveProfile pour « {_selected.Name} » : {(saved ? "OK" : "ÉCHEC")}");
        if (!saved) return;
        bool ok = _orchestrator.SwitchTo(_selected);
        FileLog.Write("switch", $"SwitchTo « {_selected.Name} » : {(ok ? "OK" : "ÉCHEC")}");
        LoadIconCatalog();
        LoadTaskbarPins();
        SetStatus(ok ? Loc.Format("Status_ProfileAppliedFormat", _selected.Name) : Loc.Format("Status_ProfileApplyFailedFormat", _selected.Name));
        RefreshState();
    }

    private void BrowseWallpaper_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = Loc.Get("Dialog_ImageFilter"),
            Title = Loc.Get("Dialog_ChooseWallpaper"),
        };
        if (dlg.ShowDialog() == true) WallpaperPathBox.Text = dlg.FileName;
    }

    // ---------- Icônes ----------

    private int CurrentDpi()
    {
        var source = PresentationSource.FromVisual(this);
        double scale = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        return Math.Max(96, (int)Math.Round(96 * scale));
    }

    private static string LayoutKey(IEnumerable<IconLayoutItem> items) =>
        string.Join(";", items
            .OrderBy(i => i.ItemName, StringComparer.OrdinalIgnoreCase)
            .Select(i => $"{i.ItemName}@{i.MonitorId}:{i.Dpi}:{i.PosX},{i.PosY}"));

    private static bool HasDuplicateSnapshotNames(IEnumerable<IconLayoutItem> items) =>
        items.GroupBy(i => i.ItemName, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1);

    /// <summary>
    /// Capture continue des positions du profil ACTIF : si l'écran est stable (même
    /// disposition sur 2 ticks espacés de 250 ms), que son ensemble d'icônes est celui du
    /// profil actif, et qu'elle diffère de la base, la disposition est mémorisée.
    /// C'est elle qui rend « je déplace un icône, je change de profil, je reviens :
    /// tout est à sa place » — l'arrangement est déjà en base AVANT la bascule.
    /// Suspendue 13 s après un changement de profil actif (voir constructeur).
    /// Adaptive pacing : si le profil n'a pas encore de layout sauvegardé, la capture
    /// ne peut rien mémoriser (tous les noms d'icônes sont « étrangers » face à la
    /// visibilité globale), donc on évite le snapshot COM lourd et on repasse à 250 ms
    /// dès qu'un layout devient disponible. En conditions normales, le tick s'espace à 1 s
    /// quand rien ne change, ce qui évite la surcharge CPU perçue.
    /// </summary>
    private void ContinuousLayoutCapture_Tick(object? sender, EventArgs e)
    {
        try
        {
            string? activeId = ActiveProfileId();
            if (activeId is null)
            {
                _contCaptureNextProbeUtc = DateTime.UtcNow.AddMilliseconds(250);
                return;
            }
            if (!string.Equals(activeId, _contCaptureActiveId, StringComparison.Ordinal))
            {
                _contCaptureActiveId = activeId;
                _contCaptureSuppressUntil = DateTime.UtcNow.AddSeconds(13);
                _contCaptureLastKey = null;
                _contCaptureStablePolls = 0;
                _contCaptureNextProbeUtc = DateTime.UtcNow.AddMilliseconds(250);
                return;
            }
            // Adaptive pacing : en mode « vide » (pas de layout sauvegardé), le probe
            // s'espace à 1 s ; en mode plein (layout sauvegardé), à 250 ms.
            if (DateTime.UtcNow < _contCaptureNextProbeUtc) return;

            if (_orchestrator.IsLayoutSettling || _orchestrator.IsLayoutCaptureBlocked)
            {
                _contCaptureLastKey = null;
                _contCaptureStablePolls = 0;
                _contCaptureNextProbeUtc = DateTime.UtcNow.AddMilliseconds(250);
                return;
            }
            if (DateTime.UtcNow < _contCaptureSuppressUntil) return;

            var profile = _store.GetProfile(activeId);
            if (profile is null || profile.DeletedAt is not null)
            {
                _contCaptureNextProbeUtc = DateTime.UtcNow.AddMilliseconds(250);
                return;
            }

            // Bail early when there is no saved layout for this profile.
            // SnapshotAuto (trouver les icônes du bureau via COM) est lourd et,
            // face à la visibilité globale, tous les noms d'icônes apparaissent comme
            // "étrangers" — aucune capture n'a lieu. On repasse à 1 s pour éviter
            // la surcharge CPU ; on remet le compteur à zéro pour un redémarrage propre
            // si le layout devient disponible plus tard.
            var saved = _store.LoadIconLayout(activeId);
            if (saved.Count == 0)
            {
                _contCaptureLastKey = null;
                _contCaptureStablePolls = 0;
                _contCaptureNextProbeUtc = DateTime.UtcNow.AddMilliseconds(1000);
                return;
            }
            if (!_icons.AreLayoutMonitorsAvailable(saved)) return;

            // Mode plein : le prochain probe peut venir à 250 ms.
            _contCaptureNextProbeUtc = DateTime.UtcNow.AddMilliseconds(250);

            // Après Ctrl+Win+Flèche, Explorer peut déjà montrer le nouveau bureau
            // alors que le tick de synchronisation n'a pas encore changé activeProfileId.
            // Ne jamais capturer cette vue sous l'ancien profil pendant cette fenêtre.
            bool IsExpectedDesktop()
            {
                if (!_virtualDesktops.TryGetCurrentDesktopId(out Guid currentVd))
                    return profile.VirtualDesktopGuid is null && _lastSeenVdId is null;
                return (profile.VirtualDesktopGuid is null || profile.VirtualDesktopGuid == currentVd) &&
                    (_lastSeenVdId is null || _lastSeenVdId == currentVd);
            }
            if (!IsExpectedDesktop())
            {
                _contCaptureLastKey = null;
                _contCaptureStablePolls = 0;
                return;
            }

            var snap = _icons.SnapshotAuto();
            if (snap.Count == 0) return;

            // Auto-arrange actif : l'écran montre la grille imposée par Explorer, pas la
            // disposition de l'utilisateur. Capturer écraserait le layout mémorisé par
            // cette grille (corruption réelle du 11/12, les deux profils en x=0).
            if (_icons.IsAutoArrangeOn())
            {
                _contCaptureLastKey = null; _contCaptureStablePolls = 0;
                if (!_contCaptureAutoWarned)
                {
                    _contCaptureAutoWarned = true;
                    FileLog.Write("icons", "Capture continue suspendue : 'Réorganiser automatiquement' actif — désactivez-le (clic droit sur le bureau > Affichage) pour que les positions par profil soient mémorisées/restaurées");
                }
                return;
            }
            _contCaptureAutoWarned = false;

            if (HasDuplicateSnapshotNames(snap))
            {
                _contCaptureLastKey = null; _contCaptureStablePolls = 0;
                FileLog.Write("icons", "Capture continue suspendue : plusieurs icônes ont le même nom affiché; leur identité est ambiguë");
                return;
            }

            var expected = _store.ExpectedSnapshotNames(activeId);
            var savedNames = saved.Select(i => i.ItemName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (snap.Any(i => !expected.Contains(i.ItemName) && !savedNames.Contains(i.ItemName)))
            {
                _contCaptureLastKey = null; _contCaptureStablePolls = 0;
                return; // écran d'un autre profil (staging en cours, autre VD…) : rien à capturer
            }
            if (!IconLayoutCapture.ContainsExpectedSavedItems(snap, saved, expected))
            {
                _contCaptureLastKey = null; _contCaptureStablePolls = 0;
                if (!_contCaptureIncompleteWarned)
                    FileLog.Write("icons", "Capture continue suspendue : icônes attendues absentes de la vue");
                _contCaptureIncompleteWarned = true;
                return;
            }
            _contCaptureIncompleteWarned = false;

            string key = LayoutKey(snap);
            if (key == _contCaptureLastKey) _contCaptureStablePolls++;
            else { _contCaptureLastKey = key; _contCaptureStablePolls = 0; }
            if (_contCaptureStablePolls < 1) return; // pas encore stable (glisser-déposer en cours…)

            if (key == LayoutKey(_store.LoadVisibleIconLayout(activeId))) return;
            if (_orchestrator.IsLayoutSettling || _orchestrator.IsLayoutCaptureBlocked ||
                ActiveProfileId() != activeId || !IsExpectedDesktop())
            {
                _contCaptureLastKey = null; _contCaptureStablePolls = 0;
                return;
            }

            _store.SaveVisibleIconLayout(activeId, snap);
            FileLog.Write("icons", $"Capture continue : positions {profile.Name} mises à jour ({snap.Count} icônes)");
        }
        catch (Exception ex)
        {
            FileLog.Write("icons", $"Capture continue ignorée : {ex.Message}");
            _contCaptureLastKey = null; _contCaptureStablePolls = 0;
        }
    }

    private void SnapshotIcons_Click(object sender, RoutedEventArgs e) => SnapshotIconsForCurrentSelection();

    /// <summary>Capture les positions affichées et les mémorise pour le profil donné. Ne jamais écraser par du vide. Retourne le nombre capturé.</summary>
    /// <param name="verifySet">true (démarrage, bascule d'icône « immédiate ») : refuse un écran
    /// montrant un autre profil (noms étrangers à l'ensemble attendu). false pour la capture
    /// MANUELLE explicite (l'utilisateur affirme que l'écran est celui du profil actif).</param>
    private int CaptureLayoutTo(DesktopProfile profile, bool verifySet = true)
    {
        try
        {
            if (_orchestrator.IsLayoutSettling)
            {
                FileLog.Write("icons", "Capture ignorée : restauration du profil en cours");
                return 0;
            }
            if (verifySet && _orchestrator.IsLayoutCaptureBlocked)
            {
                FileLog.Write("icons", "Capture automatique ignorée : restauration précédente incomplète");
                return 0;
            }
            bool IsExpectedDesktop() => profile.VirtualDesktopGuid is not Guid expected ||
                (_virtualDesktops.TryGetCurrentDesktopId(out Guid current) && current == expected);
            if (!IsExpectedDesktop())
            {
                FileLog.Write("icons", $"Capture des positions {profile.Name} ignorée : bureau virtuel non confirmé");
                return 0;
            }
            if (!_icons.AreLayoutMonitorsAvailable(_store.LoadIconLayout(profile.Id)))
            {
                FileLog.Write("icons", $"Capture des positions {profile.Name} ignorée : écran mémorisé indisponible");
                return 0;
            }
            var items = _icons.SnapshotAuto();
            if (items.Count == 0) return 0;
            if (_icons.IsAutoArrangeOn())
            {
                FileLog.Write("icons", $"Capture des positions {profile.Slug} ignorée : 'Réorganiser automatiquement' actif (positions imposées par Explorer, sans signification)");
                return 0;
            }
            if (HasDuplicateSnapshotNames(items))
            {
                FileLog.Write("icons", $"Capture des positions {profile.Slug} ignorée : noms d'icônes non uniques");
                return 0;
            }
            if (verifySet)
            {
                var expected = _store.ExpectedSnapshotNames(profile.Id);
                var saved = _store.LoadIconLayout(profile.Id);
                var savedNames = saved.Select(i => i.ItemName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var foreign = items.FirstOrDefault(i => !expected.Contains(i.ItemName) && !savedNames.Contains(i.ItemName));
                if (foreign is not null)
                {
                    FileLog.Write("icons", $"Capture des positions {profile.Slug} ignorée (écran étranger : {foreign.ItemName})");
                    return 0;
                }
                if (!IconLayoutCapture.ContainsExpectedSavedItems(items, saved, expected))
                {
                    FileLog.Write("icons", $"Capture des positions {profile.Name} ignorée : vue incomplète");
                    return 0;
                }
            }
            if (!IsExpectedDesktop())
            {
                FileLog.Write("icons", $"Capture des positions {profile.Name} annulée : bureau virtuel changé pendant la lecture");
                return 0;
            }
            _store.SaveVisibleIconLayout(profile.Id, items);
            if (!verifySet) _orchestrator.AllowLayoutCapture();
            FileLog.Write("icons", $"Positions {profile.Slug} mémorisées : {items.Count} icônes");
            return items.Count;
        }
        catch (Exception ex)
        {
            FileLog.Write("icons", $"Capture des positions {profile.Slug} échouée : {ex.Message}");
            return 0;
        }
    }

    private void SnapshotIconsForCurrentSelection()
    {
        if (_selected is null) { SetStatus(Loc.Get("Status_SelectProfile")); return; }
        if (_orchestrator.IsLayoutSettling) { SetStatus(Loc.Get("Status_RestoringProfile")); return; }
        if (_icons.IsAutoArrangeOn()) { SetStatus(Loc.Get("Status_DisableAutoArrange")); return; }
        try
        {
            // Ce qui est AFFICHÉ appartient au profil actif : la capture va donc au profil
            // actif en base (et non au profil simplement sélectionné dans la liste).
            var target = (ActiveProfileId() is { } aid ? _store.GetProfile(aid) : null) ?? _selected;
            if (target.DeletedAt is not null) target = _selected;
            int captured = CaptureLayoutTo(target, verifySet: false); // explicite : l'écran fait foi
            if (captured == 0) { SetStatus(Loc.Get("Status_NoIconsRead")); return; }
            string itemsNote = Loc.Format("Status_LayoutCapturedFormat", target.Name, captured);

            // Associer le bureau virtuel courant au profil dont les icônes sont AFFICHÉES
            // (target = profil actif), JAMAIS au profil simplement sélectionné dans la liste :
            // sélectionner Pro pendant que Dev est à l'écran liait Pro au bureau de Dev
            // (deux profils sur le même GUID -> la synchro appliquait ensuite le mauvais
            // profil selon le bureau navigué, icônes mélangées — bug réel).
            string note = "";
            if (_virtualDesktops.TryGetCurrentDesktopId(out Guid vdId) && target.VirtualDesktopGuid != vdId)
            {
                var owner = _store.ListProfiles()
                    .FirstOrDefault(p => p.Id != target.Id && p.VirtualDesktopGuid == vdId);
                if (owner is not null)
                {
                    FileLog.Write("icons", $"Association VD ignorée : bureau {vdId} déjà lié à « {owner.Name} » (capture pour « {target.Name} »)");
                    note = Loc.Format("Status_VdAlreadyLinkedToOtherFormat", owner.Name);
                }
                else
                {
                    target.VirtualDesktopGuid = vdId;
                    _store.UpsertProfile(target);
                    SyncSelectedVdGuid(target);
                    note = Loc.Format("Status_VdAssociatedFormat", target.Name, vdId);
                    RefreshVirtualDesktopInfo();
                }
            }
            IconInfo.Text = _icons.GetStatus().Detail;
            SetStatus(itemsNote + note);
        }
        catch (Exception ex)
        {
            SetStatus(Loc.Format("Status_IconsCaptureFailedFormat", ex.Message));
        }
    }

    private void RestoreIcons_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) { SetStatus(Loc.Get("Status_SelectProfile")); return; }
        if (_orchestrator.IsLayoutSettling) { SetStatus(Loc.Get("Status_RestoringProfile")); return; }
        if (ActiveProfileId() != _selected.Id) { SetStatus(Loc.Get("Status_SwitchToProfileFirst")); return; }
        var layout = _store.LoadVisibleIconLayout(_selected.Id);
        if (layout.Count == 0) { SetStatus(Loc.Get("Status_NoLayoutCaptured")); return; }
        Guid? desktop = _virtualDesktops.TryGetCurrentDesktopId(out Guid current) ? current : null;
        int placed = _icons.Restore(layout, () => _orchestrator.IsLayoutSettling ||
            (desktop is Guid expected && (!_virtualDesktops.TryGetCurrentDesktopId(out Guid now) || now != expected)));
        if (placed == layout.Count) _orchestrator.AllowLayoutCapture();
        else _orchestrator.BlockLayoutCapture();
        IconInfo.Text = _icons.GetStatus().Detail;
        SetStatus(Loc.Format("Status_IconsRestoredFormat", placed, layout.Count));
    }

    // ---------- Liaison bureau virtuel Windows ----------

    private void LinkVirtualDesktop_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) { SetStatus(Loc.Get("Status_SelectProfile")); return; }
        if (!TrySaveProfile()) return; // persiste nom/wallpaper courants avant liaison (échec => abandon)

        var status = _virtualDesktops.GetStatus();
        if (status.State == FeatureState.Unsupported)
        {
            SetStatus(Loc.Format("Status_VdUnavailableFormat", status.Detail));
            return;
        }

        var known = _virtualDesktops.EnumerateDesktopIds();
        if (_selected.VirtualDesktopGuid is { } existing && known.Contains(existing))
        {
            bool named = _virtualDesktops.TrySetDesktopName(existing, _selected.Name);
            RefreshVirtualDesktopInfo();
            RefreshVirtualDesktopMapping();
            SetStatus(named ? Loc.Format("Status_VdAlreadyLinkedRenamedFormat", existing, _selected.Name) : Loc.Format("Status_VdAlreadyLinkedNoRenameFormat", existing));
            return;
        }

        if (_virtualDesktops.TryCreateDesktop(out Guid created))
        {
            _selected.VirtualDesktopGuid = created;
            _store.UpsertProfile(_selected);
            _loadedVdGuid = created;
            bool named = _virtualDesktops.TrySetDesktopName(created, _selected.Name);
            _store.Audit("virtualdesktop.linked", JsonSerializer.Serialize(new { _selected.Id, vd = created, named }));
            RefreshVirtualDesktopInfo();
            RefreshVirtualDesktopMapping();
            SetStatus(named ? Loc.Format("Status_VdCreatedLinkedNamedFormat", created, _selected.Name) : Loc.Format("Status_VdCreatedLinkedFormat", created));
        }
        else
        {
            SetStatus(Loc.Format("Status_VdCreateRefusedManualFormat", status.State));
        }
    }

    private void VirtualDesktopSync_Tick(object? sender, EventArgs e) => CheckVirtualDesktopSync(force: false);

    /// <summary>
    /// Applique le profil correspondant au bureau virtuel Windows courant.
    /// Correspondance 1 : lien GUID explicite (onglet Bureaux virtuels).
    /// Correspondance 2 (fallback par position, activé par défaut) :
    /// bureau N → profil N (ordre de la liste) quand le bureau n'a pas de lien GUID
    /// et que le profil à cette position n'en a pas non plus. C'est ce qui rend
    /// Ctrl+Win+Flèches → profil effectif même pour un profil jamais lié à la main
    /// (cas réel observé : profil « Dev » sans GUID). Déclenchement uniquement sur
    /// CHANGEMENT de bureau (sauf force explicite : bouton/raccourci « resynchroniser »).
    /// Retourne true si un switch a été appliqué.
    /// </summary>
    private bool CheckVirtualDesktopSync(bool force)
    {
        try
        {
            if (!_virtualDesktops.TryGetCurrentDesktopId(out Guid current)) return false;
            if (!force && _lastSeenVdId == current) return false;
            _lastSeenVdId = current;

            var profiles = _store.ListProfiles();
            var profile = profiles.FirstOrDefault(p => p.VirtualDesktopGuid == current);
            string mode = Loc.Get("VdSync_ModeGuidLink");
            if (profile is null && PositionalSyncEnabled())
            {
                var ids = _virtualDesktops.EnumerateDesktopIds();
                int index = ids.ToList().IndexOf(current);
                if (index >= 0 && index < profiles.Count && profiles[index].VirtualDesktopGuid is null)
                {
                    profile = profiles[index];
                    mode = Loc.Get("VdSync_ModePosition");
                }
            }
            if (profile is null) return false; // bureau non lié/non positionné : on ne combat pas l'utilisateur
            string? previousActiveId = ActiveProfileId();
            if (previousActiveId == profile.Id) return false;

            FileLog.Write("vdsync", $"Changement de bureau virtuel Windows -> profil {profile.Name} ({mode})");
            bool ok = _orchestrator.SwitchTo(profile, captureLayout: false);
            if (ok)
            {
                if (_selected is not null && _selected.Id == previousActiveId &&
                    ProfileNameBox.Text.Trim() == _selected.Name &&
                    (WallpaperPathBox.Text.Trim() == (_selected.WallpaperPath ?? "")))
                    SelectProfileBySlug(profile.Slug);
                else
                    LoadIconCatalog();
                SetStatus(Loc.Format("Status_ProfileSyncedFormat", profile.Name, mode));
            }
            else
            {
                // Switch perdu (verrou déjà pris par un switch encore en cours lors d'une
                // bascule RAPIDE) : ne pas marquer ce bureau comme « vu » — le tick suivant
                // (500 ms) réessaiera, au lieu de rester durablement sur le mauvais profil
                // jusqu'au prochain changement de bureau.
                _lastSeenVdId = null;
                FileLog.Write("vdsync", $"Switch vers {profile.Name} différé (verrou occupé), nouvel essai au tick suivant");
            }
            return ok;
        }
        catch (Exception ex)
        {
            FileLog.Write("vdsync", $"Synchro VD en échec : {ex.Message}");
            return false;
        }
    }

    /// <summary>Fallback par position actif sauf désactivation explicite en base (META « vdSync.positionalFallback » = « 0 »).</summary>
    private bool PositionalSyncEnabled() => _store.GetMeta("vdSync.positionalFallback") != "0";

    // ---------- Correspondance manuelle profils <-> bureaux virtuels Windows ----------

    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RefreshVirtualDesktopMapping();
        if (IconsTabItem?.IsSelected == true) LoadIconCatalog();
        if (TaskbarPinsTabItem?.IsSelected == true) LoadTaskbarPins();
    }

    /// <summary>
    /// Affiche la correspondance bureaux virtuels <-> profil, centrée sur le profil
    /// sélectionné dans la sidebar. Si aucun profil n'est sélectionné, le panneau est vidé.
    /// </summary>
    private void RefreshVirtualDesktopMapping()
    {
        // Le panneau n'existe que dans l'onglet Profil (carte Bureaux virtuels).
        if (VdMappingPanel is null) return;

        VdMappingPanel.Children.Clear();

        if (_selected is null)
        {
            VdMappingPanel.Children.Add(new TextBlock
            {
                Text = Loc.Get("VdMapping_NoProfileSelected"),
                Foreground = (Brush)this.FindResource("DsMuted"),
                Margin = new Thickness(0, 0, 0, 6),
            });
            return;
        }

        {
            _virtualDesktops.ResetProbe();
            var status = _virtualDesktops.GetStatus();
            var ids = _virtualDesktops.EnumerateDesktopIds();
            _virtualDesktops.TryGetCurrentDesktopId(out Guid currentId);

            var names = new Dictionary<Guid, string?>();
            foreach (var id in ids)
                names[id] = _virtualDesktops.TryGetDesktopName(id, out string? n) ? n : null;

            // Ressources du thème (lisibles en mode sombre comme en mode clair)
            Brush fg = (Brush)this.FindResource("DsForeground");
            Brush muted = (Brush)this.FindResource("DsMuted");
            Style cardStyle = (Style)this.FindResource("Ds.Card");
            Style bodyStyle = (Style)this.FindResource("Ds.Text.Body");
            Style labelStyle = (Style)this.FindResource("Ds.Text.Label");
            Style headingStyle = (Style)this.FindResource("Ds.Text.Heading");
            Style comboStyle = (Style)this.FindResource("Ds.Input.Combo");
            Style btnStyle = (Style)this.FindResource("Ds.Button.Secondary");

            // ================= Carte : bureau virtuel lié au profil =================
            var currentCard = new Border { Style = cardStyle, Margin = new Thickness(0, 0, 0, 12) };
            var currentStack = new StackPanel();
            currentStack.Children.Add(new TextBlock
            {
                Text = Loc.Format("VdMapping_HeadingFormat", _selected.Name),
                Style = headingStyle,
                Margin = new Thickness(0, 0, 0, 8),
            });

            Guid? linkedId = _selected.VirtualDesktopGuid;
            bool isLinked = linkedId is not null && ids.Contains(linkedId.Value);

            if (!isLinked)
            {
                currentStack.Children.Add(new TextBlock
                {
                    Text = Loc.Get("VdMapping_NoneLinked"),
                    Foreground = muted,
                    Style = bodyStyle,
                    Margin = new Thickness(0, 0, 0, 4),
                });
            }
            else
            {
                Guid id = linkedId.GetValueOrDefault();
                string nm = names.TryGetValue(id, out string? n) && n is { Length: > 0 } ? n : Loc.Get("Common_NoName");
                string current = id == currentId ? Loc.Get("VdMapping_CurrentSuffix") : "";
                currentStack.Children.Add(new TextBlock
                {
                    Text = $"« {nm} »{current}",
                    Foreground = fg,
                    Style = bodyStyle,
                    Margin = new Thickness(0, 0, 0, 2),
                });
                currentStack.Children.Add(new TextBlock
                {
                    Text = id.ToString()[..8] + "…",
                    Foreground = muted,
                    Style = labelStyle,
                    Margin = new Thickness(0, 0, 0, 0),
                });
            }
            currentCard.Child = currentStack;
            VdMappingPanel.Children.Add(currentCard);

            // ================= Carte : choisir / créer le bureau virtuel =================
            var selectCard = new Border { Style = cardStyle };
            var selectStack = new StackPanel();
            selectStack.Children.Add(new TextBlock
            {
                Text = Loc.Get("VdMapping_CreateHeading"),
                Style = headingStyle,
                Margin = new Thickness(0, 0, 0, 10),
            });

            var createButton = new Button
            {
                Content = Loc.Format("VdMapping_CreateButtonFormat", _selected.Name),
                Tag = _selected.Id,
                Margin = new Thickness(0, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(16, 8, 16, 8),
            };
            try { createButton.Style = btnStyle; } catch { }
            createButton.Click += CreateVdForProfile_Click;

            selectStack.Children.Add(createButton);
            selectCard.Child = selectStack;
            VdMappingPanel.Children.Add(selectCard);
        }
    }

    private void VdMappingCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Le dropdown a été supprimé : méthode conservée pour la compilation, non appelée.
    }

    /// <summary>Resynchronise l'objet sélectionné (onglet Profil) après un changement de lien VD externe à lui.</summary>
    private void SyncSelectedVdGuid(DesktopProfile profile)
    {
        if (_selected?.Id != profile.Id) return;
        _selected.VirtualDesktopGuid = profile.VirtualDesktopGuid;
        _loadedVdGuid = profile.VirtualDesktopGuid;
        RefreshVirtualDesktopInfo();
    }

    private void CreateVdForProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string profileId) return;
        var profile = _store.GetProfile(profileId);
        if (profile is null) return;

        var status = _virtualDesktops.GetStatus();
        if (status.State == FeatureState.Unsupported)
        {
            SetStatus(Loc.Format("Status_CannotCreateOnBuildFormat", status.Detail));
            return;
        }
        if (!_virtualDesktops.TryCreateDesktop(out Guid created))
        {
            SetStatus(Loc.Format("Status_VdCreateRefusedForFormat", profile.Name, status.State));
            return;
        }

        profile.VirtualDesktopGuid = created;
        _store.UpsertProfile(profile);
        bool renamed = _virtualDesktops.TrySetDesktopName(created, profile.Name);
        _store.Audit("virtualdesktop.created.manual", JsonSerializer.Serialize(new { profile.Id, vd = created, renamed }));
        SyncSelectedVdGuid(profile);
        SetStatus(renamed ? Loc.Format("Status_VdCreatedLinkedToNamedFormat", profile.Name) : Loc.Format("Status_VdCreatedLinkedToFormat", profile.Name));
        RefreshVirtualDesktopMapping();
    }

    // ---------- Icônes par profil (visibilité) ----------

    private static string? ResolveItemPath(DesktopCatalogItem item, System.Collections.Generic.IEnumerable<string?> dirs)
    {
        foreach (string? dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string candidate = Path.Combine(dir, item.FileName);
            if (File.Exists(candidate) || Directory.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>Icône de dossier via le shell (SHGetFileInfo avec FILE_ATTRIBUTE_DIRECTORY).</summary>
    private static global::System.Drawing.Icon? ShellFolderIcon()
    {
        if (ShellGetFileInfo(null, 0x10 /* FILE_ATTRIBUTE_DIRECTORY */, out var info, (uint)Marshal.SizeOf<ShellFileInfo>(), 0x100 /* SHGFI_ICON */ | 0x10 /* SHGFI_USEFILEATTRIBUTES */) != IntPtr.Zero
            && info.Icon != IntPtr.Zero)
        {
            try { return global::System.Drawing.Icon.FromHandle(info.Icon); }
            finally { DestroyIcon(info.Icon); }
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public IntPtr iIcon;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ShellGetFileInfo(string? path, uint attributes, out ShellFileInfo info, uint size, uint flags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHGetFileInfo")]
    private static extern IntPtr ShellGetFileInfoPidl(IntPtr pidl, uint attributes, out ShellFileInfo info, uint size, uint flags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr pidl, uint flags, out IntPtr eaten);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    /// <summary>Vraie icône du fichier via le shell (pour un .lnk : celle de sa cible), convertie en ImageSource WPF gelée (cache par chemin).</summary>
    private System.Windows.Media.ImageSource? ExtractIconImage(string path)
    {
        if (_iconImageCache.TryGetValue(path, out var cached)) return cached;
        System.Windows.Media.ImageSource? result = null;
        try
        {
            // ExtractAssociatedIcon ne retourne rien pour les dossiers (pas de gestionnaire
            // shell enregistrable) ni pour certains fichiers sans type reconnu. On fournit
            // donc un visuel de repli pour que chaque entrée du catalogue ait une icône.
            global::System.Drawing.Icon? icon;
            if (Directory.Exists(path))
            {
                icon = ShellFolderIcon();
            }
            else
            {
                icon = global::System.Drawing.Icon.ExtractAssociatedIcon(path);
                if (icon is null) icon = global::System.Drawing.SystemIcons.Application;
            }
            result = IconToImageSource(icon);
        }
        catch { result = null; }
        _iconImageCache[path] = result;
        return result;
    }

    private static System.Windows.Media.ImageSource? IconToImageSource(global::System.Drawing.Icon? icon)
    {
        if (icon is null) return null;
        using var bmp = icon.ToBitmap();
        using var ms = new MemoryStream();
        bmp.Save(ms, global::System.Drawing.Imaging.ImageFormat.Png);
        ms.Position = 0;
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.StreamSource = ms;
        bi.EndInit();
        bi.Freeze();
        return bi;
    }

    /// <summary>
    /// Vraie icône d'une application UWP/Store via shell:AppsFolder (PIDL + SHGFI_PIDL).
    /// Nécessaire pour les épinglages AUMID : leur .lnk est un stub sans cible ni
    /// IconLocation — ExtractAssociatedIcon y ramène parfois un glyphe dégénéré
    /// (cas réel : « ChatGPT Classic » affichait une minuscule flèche, quand Copilot,
    /// même stub, rendait la bonne icône) ou rien du tout pour la forme AUMID pure.
    /// </summary>
    private System.Windows.Media.ImageSource? ExtractAppsFolderIconImage(string aumid)
    {
        string cacheKey = @"shell:AppsFolder\" + aumid;
        if (_iconImageCache.TryGetValue(cacheKey, out var cached)) return cached;

        System.Windows.Media.ImageSource? result = null;
        IntPtr pidl = IntPtr.Zero;
        try
        {
            if (SHParseDisplayName(cacheKey, IntPtr.Zero, out pidl, 0, out _) == 0 && pidl != IntPtr.Zero)
            {
                // SHGFI_ICON (0x100) | SHGFI_PIDL (0x8) ; pas de LARGEICON = taille système par défaut.
                if (ShellGetFileInfoPidl(pidl, 0, out var info, (uint)Marshal.SizeOf<ShellFileInfo>(), 0x100 | 0x8) != IntPtr.Zero
                    && info.Icon != IntPtr.Zero)
                {
                    try { result = IconToImageSource(global::System.Drawing.Icon.FromHandle(info.Icon)); }
                    finally { DestroyIcon(info.Icon); }
                }
            }
        }
        catch { result = null; }
        finally { if (pidl != IntPtr.Zero) ILFree(pidl); }

        _iconImageCache[cacheKey] = result;
        return result;
    }

    private void LoadIconCatalog()
    {
        // Rafraîchit le catalogue (icônes créées sur le bureau scopées au profil actif en base).
        // Throttlé à 10 s : le scan énumère disque + écrit en base ; le relancer à chaque
        // clic de sélection rendait l'UI saccadée. Le contenu du catalogue change rarement.
        if (DateTime.UtcNow - _lastIconCatalogScanUtc >= TimeSpan.FromSeconds(10))
        {
            _lastIconCatalogScanUtc = DateTime.UtcNow;
            try { _iconVisibility.ScanCatalog(_store, ActiveProfileId()); }
            catch (Exception ex) { FileLog.Write("icons", $"Scan avant chargement du catalogue échoué : {ex.Message}"); }
        }

        foreach (var vm in _iconVMs) vm.PropertyChanged -= IconVm_PropertyChanged;
        _iconVMs.Clear();
        IconCatalogList.Items.Clear();

        if (_selected is null)
        {
            IconProfileInfo.Text = "";
            IconCatalogStatus.Text = Loc.Get("Status_SelectProfile");
            return;
        }

        var visibility = _store.GetIconVisibilityMap(_selected.Id);
        string? activeId = ActiveProfileId();
        var activeProfile = activeId is null ? null : _store.GetProfile(activeId);
        IconProfileInfo.Text = Loc.Format("Icons_ProfileInfoFormat", _selected.Name, activeProfile?.Name ?? Loc.Get("Common_None"));

        // Dossiers où retrouver le fichier réel de chaque entrée (pour sa vraie icône),
        // par ordre de priorité : bureau affiché, stash du profil, dossier d'origine, profils/stashs.
        var userDirs = new System.Collections.Generic.List<string?>
        {
            _folders.GetCurrentDesktopFolder(),
            _iconVisibility.StashDirForSlug(_selected.Slug),
            _store.GetMeta("desktopFolder.beforeFirstSwitch"),
        };
        foreach (var p in _store.ListProfiles(includeDeleted: true))
        {
            userDirs.Add(string.IsNullOrWhiteSpace(p.DesktopFolderPath)
                ? DeskPaths.DesktopFolderForSlug(p.Slug) : p.DesktopFolderPath);
            userDirs.Add(_iconVisibility.StashDirForSlug(p.Slug));
        }
        string publicDir = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);

        foreach (var item in _store.ListCatalogItems())
        {
            bool visible = item.Kind == DesktopItemKind.Public
                || !visibility.TryGetValue(item.ItemKey, out bool v) || v;
            string? path = ResolveItemPath(item, item.Kind == DesktopItemKind.Public
                ? new System.Collections.Generic.List<string?> { publicDir }
                : userDirs);
            if (path is null)
                continue; // fichier introuvable sur le disque : retiré de la liste après scan
            var vm = new IconCatalogViewModel(item, visible, path is null ? null : ExtractIconImage(path), path is not null);
            vm.PropertyChanged += IconVm_PropertyChanged;
            _iconVMs.Add(vm);
            IconCatalogList.Items.Add(vm);
        }
        IconCatalogStatus.Text = _iconVMs.Count == 0
            ? Loc.Get("Icons_CatalogEmpty")
            : Loc.Format("Icons_KnownForFormat", _iconVMs.Count, _selected.Name);
    }

    private void IconVm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_updatingIconVisibility) return;
        if (e.PropertyName != nameof(IconCatalogViewModel.Visible)) return;
        if (sender is not IconCatalogViewModel vm || _selected is null) return;
        bool isActive = ActiveProfileId() == _selected.Id;
        if (isActive) CaptureLayoutTo(_selected);
        try
        {
            if (isActive)
            {
                var sync = _orchestrator.SetActiveIconVisibility(_selected, vm.ItemKey, vm.Visible);
                IconCatalogStatus.Text = sync.Detail + Loc.Get("Icons_RestoringPositionsSuffix");
            }
            else
            {
                _store.SetIconVisibility(_selected.Id, vm.ItemKey, vm.Visible);
                IconCatalogStatus.Text = Loc.Get("Icons_AppliedNextSwitch");
            }
            _store.Audit("icons.visibility", JsonSerializer.Serialize(new { _selected.Slug, vm.ItemKey, vm.Visible }));
        }
        catch (Exception ex)
        {
            FileLog.Write("icons", $"Modification de visibilité échouée : {ex.Message}");
            var visibility = _store.GetIconVisibilityMap(_selected.Id);
            _updatingIconVisibility = true;
            try { vm.Visible = !visibility.TryGetValue(vm.ItemKey, out bool saved) || saved; }
            finally { _updatingIconVisibility = false; }
            IconCatalogStatus.Text = Loc.Format("Icons_IncompleteFormat", ex.Message);
        }
    }

    // ---------- Barre des tâches : épinglages par profil (Freenitial/Pin-Taskbar) ----------

    /// <summary>Dossier des raccourcis épinglés à la barre des tâches Windows de l'utilisateur courant.</summary>
    private static string UserPinnedTaskBarFolder() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");

    /// <summary>Un épinglage est identifié par son chemin, avec repli sur le nom de fichier (même cible, chemins différents).</summary>
    private static bool ContainsTaskbarPin(IEnumerable<string> pins, string path)
    {
        string? file = Path.GetFileName(path);
        foreach (string p in pins)
        {
            if (string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrWhiteSpace(file) &&
                string.Equals(Path.GetFileName(p), file, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static void RemoveTaskbarPin(List<string> pins, string path)
    {
        string? file = Path.GetFileName(path);
        pins.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(file) &&
             string.Equals(Path.GetFileName(p), file, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// (Re)charge la liste des candidates : raccourcis actuellement épinglés sous Windows
    /// (User Pinned\TaskBar, blob Taskband AUMID) + épinglages enregistrés dans TOUS les
    /// profils (un élément épinglé chez un profil est proposé, décoché, aux autres).
    /// Coché = l'élément fait partie des épinglages du profil sélectionné.
    /// </summary>
    private void LoadTaskbarPins()
    {
        foreach (var vm in _taskbarPinVMs) vm.PropertyChanged -= TaskbarPinVm_PropertyChanged;
        _taskbarPinVMs.Clear();
        TaskbarPinList.Items.Clear();

        if (_selected is null)
        {
            TaskbarPinProfileInfo.Text = "";
            TaskbarPinStatus.Text = Loc.Get("Status_SelectProfile");
            RefreshTaskbarPreview();
            return;
        }

        var profile = _store.GetProfile(_selected.Id) ?? _selected;
        var activeProfile = ActiveProfileId() is { } activeId ? _store.GetProfile(activeId) : null;
        TaskbarPinProfileInfo.Text = Loc.Format("TaskbarPins_ProfileInfoFormat", profile.Name,
            activeProfile?.Name ?? Loc.Get("Common_None"));

        string pinnedDir = UserPinnedTaskBarFolder();
        var candidates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Noms réellement épinglés sous Windows EN CE MOMENT (pour CanRemove, indépendamment
        // de la source stable affichée/stockée).
        var windowsPinnedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Directory.Exists(pinnedDir))
                foreach (string file in Directory.GetFiles(pinnedDir, "*.lnk"))
                {
                    windowsPinnedFileNames.Add(Path.GetFileName(file));
                    // Source stable (menu Démarrer ou copie possédée) : le .lnk de User Pinned
                    // est VOLATILE — un unpin le supprime, le pin suivant échouait alors en
                    // « Not found » / « No items could be resolved ».
                    string stable = TaskbarPinPathResolver.ResolveStableSource(file);
                    candidates[stable] = stable;
                }
        }
        catch (Exception ex) { FileLog.Write("taskbarpins", $"Lecture des épinglages Windows échouée : {ex.Message}"); }

        // Épinglages du blob Taskband SANS .lnk (applications UWP/Store épinglées par AUMID :
        // Netflix, Microsoft Store, ChatGPT…) — invisibles depuis le seul dossier User Pinned.
        // Ils sont représentés par « shell:AppsFolder\<AUMID> », que Pin-Taskbar sait épingler/désépingler.
        var displayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var appsFolderNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Correspondances AppId <-> forme .lnk issues du blob : un même épinglage UWP/Store
        // peut exister sous les deux formes (Copilot.lnk créé par Pin-Taskbar dans User Pinned
        // ET forme AUMID « shell:AppsFolder\… » stockée dans un profil). Sans fusion, la liste
        // affiche deux lignes pour la même application (« Copilot » + « Microsoft.…!… »).
        var appIdToStable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var stableToAppId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            appsFolderNames = TaskbandPinnedReader.GetAppsFolderDisplayNames();
            foreach (var entry in TaskbandPinnedReader.ReadCurrentUserEntries())
            {
                if (entry.Retired) continue;
                if (!string.IsNullOrWhiteSpace(entry.Path))
                {
                    windowsPinnedFileNames.Add(Path.GetFileName(entry.Path));
                    string stable = TaskbarPinPathResolver.ResolveStableSource(entry.Path);
                    candidates[stable] = stable;
                    if (!string.IsNullOrWhiteSpace(entry.AppId))
                    {
                        appIdToStable[entry.AppId] = stable;
                        stableToAppId[stable] = entry.AppId;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(entry.AppId))
                {
                    string aumidPath = @"shell:AppsFolder\" + entry.AppId;
                    windowsPinnedFileNames.Add(entry.AppId);
                    candidates[aumidPath] = aumidPath;
                    if (appsFolderNames.TryGetValue(entry.AppId, out string? friendly))
                        displayNames[aumidPath] = friendly;
                }
            }
        }
        catch (Exception ex) { FileLog.Write("taskbarpins", $"Lecture du blob Taskband échouée : {ex.Message}"); }

        // Guérison des profils hérités : remplacer les chemins User Pinned périmés
        // (fichier supprimé au dernier unpin) par leur source stable, et persister.
        // Clé d'équivalence pour la déduplication du STOCKAGE : un même épinglage peut être
        // enregistré sous ses deux formes (AUMID « shell:AppsFolder\… » ET .lnk stable relié
        // par le blob — ex. dev a accumulé les deux pour ChatGPT/Copilot). Les deux formes
        // partagent la même clé (le chemin .lnk stable) : une seule est conservée en profil.
        string EquivalenceKey(string stablePath)
        {
            const string prefix = @"shell:AppsFolder\";
            if (stablePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                appIdToStable.TryGetValue(stablePath[prefix.Length..], out string? mapped))
                return mapped;
            return stablePath;
        }

        List<string> HealPins(DesktopProfile prof)
        {
            var result = new List<string>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool changed = false;
            foreach (string p in prof.PinnedTaskbarItems)
            {
                if (string.IsNullOrWhiteSpace(p)) { changed = true; continue; }
                string stable = TaskbarPinPathResolver.ResolveStableSource(p);
                if (!string.Equals(stable, p, StringComparison.OrdinalIgnoreCase)) changed = true;
                if (seenKeys.Add(EquivalenceKey(stable))) result.Add(stable);
                else changed = true;
            }
            if (changed)
            {
                prof.PinnedTaskbarItems = result;
                try { _store.UpsertProfile(prof); }
                catch (Exception ex) { FileLog.Write("taskbarpins", $"Guérison des épinglages de « {prof.Name} » non persistée : {ex.Message}"); }
                FileLog.Write("taskbarpins", $"Épinglages de « {prof.Name} » guéris vers des sources stables : [{string.Join("; ", result)}]");
            }
            return result;
        }

        // Forme canonique d'un épinglage de profil DANS LA LISTE uniquement (le stockage
        // du profil n'est pas réécrit : la forme AUMID y reste, elle est stable) : si un
        // épinglage AUMID correspond à une entrée du blob déjà pourvue d'un .lnk, on retombe
        // sur la forme .lnk déjà candidate au lieu d'exposer un doublon.
        string CanonicalCandidate(string p)
        {
            const string prefix = @"shell:AppsFolder\";
            if (p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                appIdToStable.TryGetValue(p[prefix.Length..], out string? stable))
                return stable;
            return p;
        }

        var healed = HealPins(profile);
        _selected.PinnedTaskbarItems = healed;
        foreach (string p in healed)
        {
            string canon = CanonicalCandidate(p);
            candidates[canon] = canon;
        }

        // Épinglages des AUTRES profils : toujours proposés (décochés) pour le profil
        // sélectionné — un élément épinglé chez « dev » (ex. Gemini) doit être
        // disponible à cocher chez « Pro »/« Perso » sans le ré-pin Windows au préalable.
        foreach (var other in _store.ListProfiles())
        {
            if (other.Id == profile.Id) continue;
            foreach (string p in HealPins(other))
            {
                string canon = CanonicalCandidate(p);
                if (!ContainsTaskbarPin(candidates.Values, canon)) candidates[canon] = canon;
                if (p.StartsWith(@"shell:AppsFolder\", StringComparison.OrdinalIgnoreCase))
                {
                    string aumid = p[@"shell:AppsFolder\".Length..];
                    if (appsFolderNames.TryGetValue(aumid, out string? friendly))
                        displayNames[p] = friendly;
                }
            }
        }

        // Noms d'affichage des formes AUMID encore candidates (épinglage enregistré dans un
        // profil mais pas actuellement épinglé sous Windows) : sans cela s'affiche le titre
        // brut « Microsoft.…!… » au lieu du nom de l'application.
        foreach (string c in candidates.Values)
        {
            const string pf = @"shell:AppsFolder\";
            if (c.StartsWith(pf, StringComparison.OrdinalIgnoreCase) && !displayNames.ContainsKey(c) &&
                appsFolderNames.TryGetValue(c[pf.Length..], out string? fn))
                displayNames[c] = fn;
        }

        foreach (string path in candidates.Values.OrderBy(
            p => displayNames.TryGetValue(p, out string? f) ? f : TaskbarPinItemViewModel.DisplayNameFor(p),
            StringComparer.CurrentCultureIgnoreCase))
        {
            // AppId de cette ligne : relié par le blob (forme .lnk) ou porté par la forme AUMID.
            string? vmAppId = null;
            if (stableToAppId.TryGetValue(path, out string? mappedAppId)) vmAppId = mappedAppId;
            else if (path.StartsWith(@"shell:AppsFolder\", StringComparison.OrdinalIgnoreCase))
                vmAppId = path[@"shell:AppsFolder\".Length..];

            // Coché si l'enregistrement du profil porte l'une ou l'autre forme de l'épinglage.
            bool pinned = ContainsTaskbarPin(profile.PinnedTaskbarItems, path)
                || (vmAppId is not null &&
                    ContainsTaskbarPin(profile.PinnedTaskbarItems, @"shell:AppsFolder\" + vmAppId));
            // Retirable de la liste seulement s'il est enregistré dans CE profil et pas
            // épinglé sous Windows en ce moment (sinon il réapparaîtrait au chargement).
            // Les éléments hérités des autres profils n'ont pas de « × » : ils restent
            // proposés, décochés, dans tous les profils.
            bool canRemove = pinned && !windowsPinnedFileNames.Contains(Path.GetFileName(path));
            ImageSource? icon = null;
            try
            {
                // AppId connu (forme .lnk reliée par le blob ou forme AUMID pure) : l'icône
                // AppsFolder est la vraie icône de l'application — le .lnk stub UWP n'a ni
                // cible ni IconLocation et son icône associée peut être dégénérée (ChatGPT).
                // Repli sur l'icône associée du fichier quand l'AppId n'est pas un AUMID
                // AppsFolder (ex. AppId = chemin d'exe d'une application classique).
                if (vmAppId is not null) icon = ExtractAppsFolderIconImage(vmAppId);
                if (icon is null && File.Exists(path)) icon = ExtractIconImage(path);
            }
            catch { /* icône de repli absente : ligne sans visuel */ }
            var vm = new TaskbarPinItemViewModel(path, pinned, icon, canRemove,
                displayNames.TryGetValue(path, out string? friendlyName) ? friendlyName : null, vmAppId);
            vm.PropertyChanged += TaskbarPinVm_PropertyChanged;
            _taskbarPinVMs.Add(vm);
            TaskbarPinList.Items.Add(vm);
        }

        TaskbarPinStatus.Text = _taskbarPinVMs.Count == 0
            ? Loc.Get("TaskbarPins_Empty")
            : Loc.Format("TaskbarPins_CountFormat", profile.PinnedTaskbarItems.Count, profile.Name);
        RefreshTaskbarPreview();
    }

    /// <summary>
    /// Preview « barre des tâches » de l'onglet : icônes seules (sans titre) des épinglages
    /// cochés du profil sélectionné, dans l'ordre du stockage du profil.
    /// </summary>
    private void RefreshTaskbarPreview()
    {
        TaskbarPreviewBar.Items.Clear();
        if (_selected is null) return;

        var profile = _store.GetProfile(_selected.Id) ?? _selected;
        var ordered = new List<TaskbarPinItemViewModel>();
        foreach (string pin in profile.PinnedTaskbarItems)
        {
            var vm = _taskbarPinVMs.FirstOrDefault(v =>
                string.Equals(v.Path, pin, StringComparison.OrdinalIgnoreCase) ||
                (v.AppId is not null &&
                 string.Equals(@"shell:AppsFolder\" + v.AppId, pin, StringComparison.OrdinalIgnoreCase)));
            if (vm is not null && !ordered.Contains(vm)) ordered.Add(vm);
        }
        foreach (var vm in _taskbarPinVMs)
            if (vm.Pinned && !ordered.Contains(vm)) ordered.Add(vm);

        foreach (var vm in ordered) TaskbarPreviewBar.Items.Add(vm);
    }

    /// <summary>
    /// Coche/décoche d'un épinglage : enregistré dans le profil sélectionné ; si c'est le profil
    /// actif, appliqué immédiatement à la barre des tâches via Pin-Taskbar (sans redémarrer Explorer).
    /// En cas d'échec, le changement est défait (magasin + case) et journalisé.
    /// </summary>
    private async void TaskbarPinVm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_updatingTaskbarPins) return;
        if (e.PropertyName != nameof(TaskbarPinItemViewModel.Pinned)) return;
        if (sender is not TaskbarPinItemViewModel vm || _selected is null) return;

        var fresh = _store.GetProfile(_selected.Id);
        if (fresh is null) return;
        bool want = vm.Pinned;
        // L'enregistrement du profil peut porter l'AUTRE forme du même épinglage
        // (AUMID stocké vs candidat .lnk canonique) : les tests/retraits couvrent les deux.
        string? aumidForm = vm.AppId is null ? null : @"shell:AppsFolder\" + vm.AppId;
        bool StoredContains(List<string> pins) =>
            ContainsTaskbarPin(pins, vm.Path) ||
            (aumidForm is not null && ContainsTaskbarPin(pins, aumidForm));
        void StoredRemove(List<string> pins)
        {
            RemoveTaskbarPin(pins, vm.Path);
            if (aumidForm is not null) RemoveTaskbarPin(pins, aumidForm);
        }
        try
        {
            // Stockage canonique : forme AUMID quand elle est connue (stable), sinon le chemin candidat.
            if (want) { if (!StoredContains(fresh.PinnedTaskbarItems)) fresh.PinnedTaskbarItems.Add(aumidForm ?? vm.Path); }
            else StoredRemove(fresh.PinnedTaskbarItems);
            _store.UpsertProfile(fresh);
            _selected.PinnedTaskbarItems = fresh.PinnedTaskbarItems;

            if (ActiveProfileId() == _selected.Id)
            {
                var res = want
                    ? await _taskbarPinService.PinAsync(vm.Path)
                    : await _taskbarPinService.UnpinAsync(vm.Path);
                if (!res.Success)
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(res.Message) ? "Pin-Taskbar" : res.Message);
                // Recharger la liste seulement si la forme du candidat a changé : un pin
                // appliqué depuis la forme AUMID vient de créer son .lnk — la ligne doit
                // passer en forme canonique .lnk pour qu'un décochage ultérieur désépingle
                // correctement. (Un simple décochage ne recharge pas : la ligne reste
                // visible et recochable.)
                if (want && vm.Path.StartsWith(@"shell:AppsFolder\", StringComparison.OrdinalIgnoreCase))
                    LoadTaskbarPins();
                TaskbarPinStatus.Text = want ? Loc.Get("TaskbarPins_PinnedNow") : Loc.Get("TaskbarPins_UnpinnedNow");
            }
            else
            {
                TaskbarPinStatus.Text = Loc.Get("Icons_AppliedNextSwitch");
            }

            _store.Audit("taskbarpins.update", JsonSerializer.Serialize(new { fresh.Slug, vm.Path, want }));
            RefreshTaskbarPreview();
        }
        catch (Exception ex)
        {
            FileLog.Write("taskbarpins", $"Mise à jour d'épinglage « {vm.Path} » échouée : {ex.Message}");
            try
            {
                var saved = _store.GetProfile(_selected.Id);
                if (saved is not null)
                {
                    if (want) StoredRemove(saved.PinnedTaskbarItems);
                    else if (!StoredContains(saved.PinnedTaskbarItems)) saved.PinnedTaskbarItems.Add(aumidForm ?? vm.Path);
                    _store.UpsertProfile(saved);
                    _selected.PinnedTaskbarItems = saved.PinnedTaskbarItems;
                }
                _updatingTaskbarPins = true;
                try { vm.Pinned = !want; } finally { _updatingTaskbarPins = false; }
                RefreshTaskbarPreview();
            }
            catch { /* le statut ci-dessous reste le retour utilisateur */ }
            TaskbarPinStatus.Text = Loc.Format("TaskbarPins_ErrorFormat", ex.Message);
        }
    }

    private async void AddTaskbarPin_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) { TaskbarPinStatus.Text = Loc.Get("Status_SelectProfile"); return; }

        var dialog = new OpenFileDialog
        {
            Title = Loc.Get("TaskbarPins_Add"),
            Filter = "Applications et raccourcis (*.exe;*.lnk;*.msc;*.cpl)|*.exe;*.lnk;*.msc;*.cpl|Tous les fichiers (*.*)|*.*",
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true) return;

        // Même guérison que LoadTaskbarPins : ne jamais stocker un .lnk volatile de User Pinned.
        string chosenPath = TaskbarPinPathResolver.ResolveStableSource(dialog.FileName);
        var fresh = _store.GetProfile(_selected.Id);
        if (fresh is null) return;
        try
        {
            if (!ContainsTaskbarPin(fresh.PinnedTaskbarItems, chosenPath))
                fresh.PinnedTaskbarItems.Add(chosenPath);
            _store.UpsertProfile(fresh);
            _selected.PinnedTaskbarItems = fresh.PinnedTaskbarItems;

            bool isActive = ActiveProfileId() == _selected.Id;
            if (isActive)
            {
                var res = await _taskbarPinService.PinAsync(chosenPath);
                if (!res.Success)
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(res.Message) ? "Pin-Taskbar" : res.Message);
            }

            _store.Audit("taskbarpins.add", JsonSerializer.Serialize(new { fresh.Slug, Path = dialog.FileName }));
            LoadTaskbarPins();
            TaskbarPinStatus.Text = isActive ? Loc.Get("TaskbarPins_PinnedNow") : Loc.Get("Icons_AppliedNextSwitch");
        }
        catch (Exception ex)
        {
            FileLog.Write("taskbarpins", $"Ajout d'épinglage « {dialog.FileName} » échoué : {ex.Message}");
            TaskbarPinStatus.Text = Loc.Format("TaskbarPins_ErrorFormat", ex.Message);
        }
    }

    private void RefreshTaskbarPins_Click(object sender, RoutedEventArgs e) => LoadTaskbarPins();

    /// <summary>Retire un élément ajouté à la main de la liste (et du profil, avec désépinage immédiat si profil actif).</summary>
    private async void RemoveTaskbarPin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not TaskbarPinItemViewModel vm || _selected is null) return;

        var fresh = _store.GetProfile(_selected.Id);
        if (fresh is null) return;
        string? aumidForm = vm.AppId is null ? null : @"shell:AppsFolder\" + vm.AppId;
        bool wasPinned = ContainsTaskbarPin(fresh.PinnedTaskbarItems, vm.Path) ||
            (aumidForm is not null && ContainsTaskbarPin(fresh.PinnedTaskbarItems, aumidForm));
        try
        {
            RemoveTaskbarPin(fresh.PinnedTaskbarItems, vm.Path);
            if (aumidForm is not null) RemoveTaskbarPin(fresh.PinnedTaskbarItems, aumidForm);
            _store.UpsertProfile(fresh);
            _selected.PinnedTaskbarItems = fresh.PinnedTaskbarItems;

            if (wasPinned && ActiveProfileId() == _selected.Id)
            {
                var res = await _taskbarPinService.UnpinAsync(vm.Path);
                if (!res.Success)
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(res.Message) ? "Pin-Taskbar" : res.Message);
            }

            _store.Audit("taskbarpins.removeFromList", JsonSerializer.Serialize(new { fresh.Slug, vm.Path }));
            LoadTaskbarPins();
        }
        catch (Exception ex)
        {
            FileLog.Write("taskbarpins", $"Retrait d'épinglage « {vm.Path} » échoué : {ex.Message}");
            TaskbarPinStatus.Text = Loc.Format("TaskbarPins_ErrorFormat", ex.Message);
        }
    }

    /// <summary>
    /// Demande « Envoyer vers → DeskSphere – Ajouter au profil N » (thread UI, via pipe ou lancement à froid).
    /// Rend l'élément visible dans le profil cible — immédiatement réconcilié si c'est le profil actif
    /// et que l'élément était déjà un élément du Bureau ; sinon le planner l'appliquera à la bascule.
    /// </summary>
    private (bool Ok, string Message) HandleAddToProfileRequest(AddToProfileRequest request)
    {
        try
        {
            var target = _store.GetProfile(request.ProfileKey);
            if (target is null)
                return (false, Loc.Format("SendTo_ProfileNotFoundFormat", request.ProfileKey));
            if (!File.Exists(request.SourcePath) && !Directory.Exists(request.SourcePath))
                return (false, Loc.Format("SendTo_ItemNotFoundFormat", request.SourcePath));

            var result = _iconVisibility.AddItemToProfile(_store, target, request.SourcePath);

            if (result.Outcome == AddToProfileOutcome.KnownDesktopItem && ActiveProfileId() == target.Id)
            {
                // Profil actif + élément déjà sur le Bureau : staging immédiat (sortie du stash
                // si nécessaire) + restauration des positions, comme un toggle de l'onglet Icônes.
                _orchestrator.SetActiveIconVisibility(target, result.ItemKey, true);
            }

            _store.Audit("icons.addToProfile", JsonSerializer.Serialize(new
            {
                target.Slug,
                result.ItemKey,
                Outcome = result.Outcome.ToString(),
                request.SourcePath,
            }));
            FileLog.Write("sendto", $"Ajout profil {target.Slug}, élément {request.SourcePath} -> {result.Message}");
            _tray.Notify("DeskSphere", result.Message);
            if (_selected is not null) LoadIconCatalog();
            return (true, result.Message);
        }
        catch (Exception ex)
        {
            FileLog.Write("sendto", $"Ajout échoué ({request.SourcePath} -> profil {request.ProfileKey}) : {ex.Message}");
            _tray.Notify(Loc.Get("Tray_FailureTitle"), ex.Message);
            return (false, ex.Message);
        }
    }

    private void ScanIconsCatalog_Click(object sender, RoutedEventArgs e)
    {
        int count = _iconVisibility.ScanCatalog(_store, ActiveProfileId());
        LoadIconCatalog();
        SetStatus(Loc.Format("Status_IconsCatalogScannedFormat", count));
    }

    // ---------- Widgets / État ----------

    private void RefreshState_Click(object sender, RoutedEventArgs e) => RefreshState();

    private void RefreshState()
    {
        try
        {
            FeaturesList.Items.Clear();
            var vd = _virtualDesktops.GetStatus();
            FeaturesList.Items.Add(Loc.Format("Feature_VirtualDesktopsFormat", vd.State, vd.Detail));
            var ic = _icons.GetStatus();
            FeaturesList.Items.Add(Loc.Format("Feature_IconsFormat", ic.State, ic.Detail));
            string? displayedFolder = _folders.GetCurrentDesktopFolder();
            FeaturesList.Items.Add(Loc.Format("Feature_DesktopFolderFormat", displayedFolder ?? Loc.Get("Common_Unreadable")) +
                (_folders.IsOneDriveManaged() ? Loc.Get("Feature_OneDriveSuffix") : ""));
            FeaturesList.Items.Add(DesktopFolderService.IsDeskSphereProfileFolder(displayedFolder)
                ? Loc.Get("Feature_LegacyWarning")
                : Loc.Get("Feature_RegistryOriginal"));

            string vdCurrent = _virtualDesktops.TryGetCurrentDesktopId(out Guid id)
                ? id.ToString()
                : Loc.Get("Common_Unknown");
            StateInfo.Text = Loc.Format("State_InfoFormat", _virtualDesktops.Build, vdCurrent);

            string logFile = Path.Combine(DeskPaths.LogsDir, $"desksphere-{DateTime.Now:yyyyMMdd}.log");
            if (File.Exists(logFile))
            {
                var lines = File.ReadAllLines(logFile);
                var last50 = lines.Skip(Math.Max(0, lines.Length - 50)).Reverse().ToArray();
                LogBox.Text = Loc.Get("State_LogHeader") + "\n" + string.Join("\n", last50);
                LogBox.ScrollToHome();
            }
            else
            {
                LogBox.Text = Loc.Get("State_LogEmpty");
            }
        }
        catch (Exception ex)
        {
            StateInfo.Text = Loc.Format("State_UnreadableFormat", ex.Message);
        }
    }

    private void RestoreOriginalFolder_Click(object sender, RoutedEventArgs e)
    {
        string? original = _store.GetMeta("desktopFolder.beforeFirstSwitch");
        if (string.IsNullOrWhiteSpace(original))
        {
            SetStatus(Loc.Get("Status_NoOriginalFolderSaved"));
            return;
        }

        try
        {
            // 1) Registre sur le dossier d'origine (+ redémarrage Explorer seulement si
            //    le registre pointait encore sur un dossier de profil legacy).
            string? current = _folders.GetCurrentDesktopFolder();
            bool registryFixed = false;
            if (!string.Equals(current, original, StringComparison.OrdinalIgnoreCase))
            {
                if (!_folders.TrySetDesktopFolder(original, force: true))
                {
                    SetStatus(Loc.Get("Status_RestoreRefused"));
                    RefreshState();
                    return;
                }
                registryFixed = true;
            }

            // 2) Toutes les icônes rangées dans les stashs reviennent sur le bureau.
            int restored = _iconVisibility.RestoreAllStashed(_store);
            _folders.RefreshDesktopView(original);

            // 3) Plus aucun profil n'est « actif » au sens staging.
            _store.SetMeta("activeProfileId", "");
            _store.Audit("folder.restored", JsonSerializer.Serialize(new { original, restored, registryFixed }));
            if (registryFixed) DesktopFolderService.RestartExplorer();
            _iconVisibility.ScanCatalog(_store, null);
            SetStatus(Loc.Format("Status_OriginalRestoredFormat", original, restored));
        }
        catch (Exception ex)
        {
            SetStatus(Loc.Format("Status_RestoreFailedFormat", ex.Message));
            FileLog.Write("folder", $"Restauration d'origine échouée : {ex.Message}");
        }
        RefreshState();
    }

    private void Backup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Base SQLite (*.db)|*.db",
            FileName = $"desksphere-backup-{DateTime.Now:yyyyMMdd-HHmm}.db",
            Title = Loc.Get("Dialog_BackupTitle"),
        };
        if (dlg.ShowDialog() != true) return;
        _store.BackupTo(dlg.FileName);
        SetStatus(Loc.Format("Status_DbSavedFormat", dlg.FileName));
    }

    // ---------- Divers ----------

    /// <summary>Sélectionne par slug (les instances de ListProfiles sont nouvelles à chaque refresh, pas d'Equals métier).</summary>
    private void SelectProfileBySlug(string slug)
    {
        for (int i = 0; i < ProfilesList.Items.Count; i++)
        {
            if ((ProfilesList.Items[i] as DesktopProfile)?.Slug == slug)
            {
                ProfilesList.SelectedIndex = i;
                return;
            }
        }
    }

    private string? ActiveProfileId()
    {
        string? id = _store.GetMeta("activeProfileId");
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    private void SetStatus(string text) => StatusText.Text = text;

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    // ---------- Paramètres (thème + accent) ----------

    // ---------- Intégrations Windows (Paramètres) ----------

    /// <summary>Retire les raccourcis « Envoyer » des profils (désactivé pour l'instant, pas de régénération).</summary>
    private void SyncSendToShortcuts()
    {
        try
        {
            SendToShortcuts.RemoveAll();
        }
        catch (Exception ex)
        {
            FileLog.Write("sendto", $"Retrait des raccourcis « Envoyer vers » échoué : {ex.Message}");
        }
    }

    private void StartTitleBarMover(string? accentHex = null)
    {
        if (_titleBarMover is not null)
        {
            _titleBarMover.SetAccent(accentHex ?? _store.GetMeta("ui.accent") ?? "#6366F1");
            return;
        }
        _titleBarMover = new TitleBarMoverService(
            _virtualDesktops,
            () => _store.ListProfiles(),
            (title, message) => _tray.Notify(title, message),
            accentHex ?? _store.GetMeta("ui.accent") ?? "#6366F1");
    }

    private void StopTitleBarMover()
    {
        _titleBarMover?.Dispose();
        _titleBarMover = null;
        FileLog.Write("vd", "Bouton barre de titre : service arrêté");
    }

    private void IntegrationCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingIntegrations) return;

        if (sender == TitleBarMoverCheck)
        {
            bool enabled = TitleBarMoverCheck.IsChecked == true;
            _store.SetMeta("ui.titleBarMover", enabled ? "1" : "0");
            _store.Audit("ui.titleBarMover", JsonSerializer.Serialize(new { enabled }));
            if (enabled) StartTitleBarMover(); else StopTitleBarMover();
        }
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        string tag = button.Tag?.ToString() ?? "Dark";
        _currentBundle = "Personnalisé";
        _currentTheme = tag;
        ApplyTheme(tag);
        _store.SetMeta("ui.theme", tag);
        _store.SetMeta("ui.bundle", _currentBundle);
        _store.Audit("ui.theme.changed", JsonSerializer.Serialize(new { theme = tag }));
        UpdateThemeButtonStates(tag);
        UpdateBundleButtonStates(_currentBundle);
    }

    private void UpdateThemeButtonStates(string activeTag)
    {
        SetThemeButtonStyle(BtnThemeDark, activeTag == "Dark");
        SetThemeButtonStyle(BtnThemeLight, activeTag == "Light");
        SetThemeButtonStyle(BtnThemeSystem, activeTag == "System");
    }

    private void SetThemeButtonStyle(Button? button, bool active)
    {
        if (button is null) return;
        var resources = Application.Current.Resources;
        if (active)
        {
            button.Background = new SolidColorBrush((Color)resources["DsAccentColor"]!);
            button.BorderBrush = new SolidColorBrush((Color)resources["DsAccentColor"]!);
            button.Foreground = GetAccentForeground((Color)resources["DsAccentColor"]!);
        }
        else
        {
            // Retour au style du bouton (Secondary : bordure seule),
            // comme les autres boutons d'action de l'application.
            button.ClearValue(Control.BackgroundProperty);
            button.ClearValue(Control.BorderBrushProperty);
            button.ClearValue(Control.ForegroundProperty);
        }
    }

    private void AccentButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        string hex = button.Tag?.ToString() ?? "#6366F1";
        _currentBundle = "Personnalisé";
        ApplyAccentColor(hex);
        ApplyWindowCaptionColor();
        _store.SetMeta("ui.accent", hex);
        _store.SetMeta("ui.bundle", _currentBundle);
        _store.Audit("ui.accent.changed", JsonSerializer.Serialize(new { accent = hex }));
        UpdateAccentButtonStates(hex);
        UpdateBundleButtonStates(_currentBundle);
    }

    private void UpdateAccentButtonStates(string activeHex)
    {
        SetAccentButtonStyle(BtnAccentIndigo, activeHex == "#6366F1");
        SetAccentButtonStyle(BtnAccentBleu, activeHex == "#3B82F6");
        SetAccentButtonStyle(BtnAccentEmerade, activeHex == "#10B981");
        SetAccentButtonStyle(BtnAccentRose, activeHex == "#EC4899");
        SetAccentButtonStyle(BtnAccentOrange, activeHex == "#F59E0B");
        SetAccentButtonStyle(BtnAccentViolet, activeHex == "#A855F7");
    }

    private void SetAccentButtonStyle(Button? button, bool active)
    {
        if (button is null) return;
        var resources = Application.Current.Resources;
        var tag = button.Tag?.ToString() ?? "#6366F1";
        var color = System.Windows.Media.ColorConverter.ConvertFromString(tag) as System.Windows.Media.Color?;
        if (color is null) return;

        if (active)
        {
            button.Background = new SolidColorBrush(color.Value);
            button.BorderBrush = new SolidColorBrush(color.Value);
            button.Foreground = GetAccentForeground(color.Value);
        }
        else
        {
            button.Background = new SolidColorBrush(color.Value);
            button.BorderBrush = new SolidColorBrush((Color)resources["DsBorderColor"]!);
            button.Foreground = GetAccentForeground(color.Value);
        }
        button.Content = active ? "✓" : string.Empty;
        button.Opacity = active ? 1.0 : 0.72;
    }

    // ----- Bundles de couleurs -----

    private record BundleColors(string Name, string Accent, string Bg, string Surface, string Panel, string Foreground,
        string Muted, string Border, string BorderHover);

    private static readonly Dictionary<string, BundleColors> Bundles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Classique"] = new BundleColors("Classique", "#6366F1", "#0A0B10", "#14151B", "#1E1F26", "#F5F5F5",
            "#9CA0A8", "#2C2E36", "#3E4049"),
        ["Sunrise"] = new BundleColors("Sunrise", "#F59E0B", "#FFF7ED", "#FED7AA", "#FFEDD5", "#7C2D12",
            "#C2410C", "#FDBA74", "#FB923C"),
        ["Forest"] = new BundleColors("Forest", "#10B981", "#ECFDF5", "#D1FAE5", "#A7F3D0", "#064E3B",
            "#047857", "#86EFAC", "#34D399"),
        ["Ocean"] = new BundleColors("Ocean", "#0EA5E9", "#F0F9FF", "#E0F2FE", "#BAE6FD", "#0C4A6E",
            "#0369A1", "#7DD3FC", "#38BDF8"),
        ["Midnight"] = new BundleColors("Midnight", "#A855F7", "#0B0C10", "#14161C", "#1E1F2B", "#F3E8FF",
            "#A78BFA", "#2E1065", "#6D28D9"),
        ["Aurora"] = new BundleColors("Aurora", "#EC4899", "#0A0A0C", "#141418", "#1E1E26", "#F9A8D4",
            "#C45499", "#2C2C36", "#3E3E49"),
    };

    private void BundleButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        string tag = button.Tag?.ToString() ?? "Classique";
        _currentBundle = tag;
        ApplyBundle(tag);
        _store.SetMeta("ui.bundle", tag);
        _store.SetMeta("ui.theme", _currentTheme);
        if (Bundles.TryGetValue(tag, out var selectedBundle))
            _store.SetMeta("ui.accent", selectedBundle.Accent);
        _store.Audit("ui.bundle.changed", JsonSerializer.Serialize(new { bundle = tag }));
        UpdateBundleButtonStates(tag);
    }

    private void ApplyBundle(string bundleKey)
    {
        if (!Bundles.TryGetValue(bundleKey, out var bc)) return;

        var resources = Application.Current.Resources;

        SetColor(resources, "DsAccentColor", ParseHex(bc.Accent));
        SetColor(resources, "DsBgColor", ParseHex(bc.Bg));
        SetColor(resources, "DsSurfaceColor", ParseHex(bc.Surface));
        SetColor(resources, "DsPanelColor", ParseHex(bc.Panel));
        SetColor(resources, "DsForegroundColor", ParseHex(bc.Foreground));
        SetColor(resources, "DsMutedColor", ParseHex(bc.Muted));
        SetColor(resources, "DsBorderColor", ParseHex(bc.Border));
        SetColor(resources, "DsBorderHoverColor", ParseHex(bc.BorderHover));

        // Déduire les variantes accent à partir de la couleur principale
        var accent = ParseHex(bc.Accent);
        byte r = (byte)Math.Max(0, accent.R - 20);
        byte g = (byte)Math.Max(0, accent.G - 20);
        byte b = (byte)Math.Max(0, accent.B - 20);
        SetColor(resources, "DsAccentHoverColor", r, g, b);
        r = (byte)Math.Max(0, accent.R - 40);
        g = (byte)Math.Max(0, accent.G - 40);
        b = (byte)Math.Max(0, accent.B - 40);
        SetColor(resources, "DsAccentActiveColor", r, g, b);

        // Déterminer le mode thème associé (clair pour Sunrise/Forest/Ocean, sombre pour les autres)
        string theme = bundleKey == "Sunrise" || bundleKey == "Forest" || bundleKey == "Ocean" ? "Light" : "Dark";
        _currentTheme = theme;

        RecreateBrushes(resources);
        ForceVisualRefresh(this);
        ApplyWindowCaptionColor();
        UpdateThemeButtonStates(_currentTheme);
        UpdateAccentButtonStates(bc.Accent);
        UpdateBundleButtonStates(bundleKey);
    }

    private static System.Windows.Media.Color ParseHex(string hex)
    {
        var c = System.Windows.Media.ColorConverter.ConvertFromString(hex) as System.Windows.Media.Color?;
        return c ?? System.Windows.Media.Colors.Indigo;
    }

    private void UpdateBundleButtonStates(string activeKey)
    {
        SetBundleButtonStyle(BtnBundleClassique, activeKey == "Classique");
        SetBundleButtonStyle(BtnBundleSunrise, activeKey == "Sunrise");
        SetBundleButtonStyle(BtnBundleForest, activeKey == "Forest");
        SetBundleButtonStyle(BtnBundleOcean, activeKey == "Ocean");
        SetBundleButtonStyle(BtnBundleMidnight, activeKey == "Midnight");
        SetBundleButtonStyle(BtnBundleAurora, activeKey == "Aurora");
    }

    private void PopulateLanguagePanel()
    {
        LanguagePanel.Children.Clear();
        foreach (var (code, nativeName) in AppCulture.Supported)
        {
            var btn = new RadioButton
            {
                Content = nativeName,
                GroupName = "LanguageGroup",
                IsChecked = string.Equals(Loc.Current, code, StringComparison.Ordinal),
            };
            // Même design que les boutons d'action (Secondary au repos, Primary coché).
            if (TryFindResource("Ds.LanguageButton") is Style langStyle) btn.Style = langStyle;
            btn.Checked += (s, e) =>
            {
                Loc.SetLanguage(code);
                // Persister la préférence (META « ui.language », relue au démarrage avant les options)
                _store.SetMeta("ui.language", code);
            };
            LanguagePanel.Children.Add(btn);
        }
    }

    private void SetBundleButtonStyle(Button? button, bool active)
    {
        if (button is null) return;
        var resources = Application.Current.Resources;
        if (active)
        {
            button.Background = new SolidColorBrush((Color)resources["DsAccentColor"]!);
            button.BorderBrush = new SolidColorBrush((Color)resources["DsAccentColor"]!);
            button.Foreground = GetAccentForeground((Color)resources["DsAccentColor"]!);
        }
        else
        {
            // Retour au style du bouton (Secondary : bordure seule),
            // comme les autres boutons d'action de l'application.
            button.ClearValue(Control.BackgroundProperty);
            button.ClearValue(Control.BorderBrushProperty);
            button.ClearValue(Control.ForegroundProperty);
        }
    }

    private void ApplyTheme(string mode)
    {
        var resources = Application.Current.Resources;
        if (mode == "Light")
        {
            SetColor(resources, "DsBgColor", 243, 244, 246);
            SetColor(resources, "DsSurfaceColor", 229, 231, 235);
            SetColor(resources, "DsPanelColor", 255, 255, 255);
            SetColor(resources, "DsForegroundColor", 17, 24, 39);
            SetColor(resources, "DsMutedColor", 107, 114, 128);
            SetColor(resources, "DsBorderColor", 209, 213, 219);
            SetColor(resources, "DsBorderHoverColor", 156, 163, 175);
        }
        else if (mode == "System")
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                bool isLight = key?.GetValue("AppsUseLightTheme") is int v && v == 1;
                ApplyTheme(isLight ? "Light" : "Dark");
            }
            catch { ApplyTheme("Dark"); }
            return;
        }
        else // Dark
        {
            SetColor(resources, "DsBgColor", 10, 11, 16);
            SetColor(resources, "DsSurfaceColor", 20, 21, 27);
            SetColor(resources, "DsPanelColor", 30, 31, 38);
            SetColor(resources, "DsForegroundColor", 245, 245, 245);
            SetColor(resources, "DsMutedColor", 156, 160, 168);
            SetColor(resources, "DsBorderColor", 44, 46, 54);
            SetColor(resources, "DsBorderHoverColor", 62, 64, 73);
        }

        RecreateBrushes(resources);
        ForceVisualRefresh(this);
        ApplyWindowCaptionColor();
        UpdateThemeButtonStates(mode);
        UpdateBundleButtonStates(_currentBundle);
    }

    private void ApplyAccentColor(string hex)
    {
        var color = System.Windows.Media.ColorConverter.ConvertFromString(hex) as System.Windows.Media.Color?;
        if (color is null) return;

        var resources = Application.Current.Resources;
        SetColor(resources, "DsAccentColor", color.Value.R, color.Value.G, color.Value.B);
        byte r = (byte)Math.Max(0, color.Value.R - 20);
        byte g = (byte)Math.Max(0, color.Value.G - 20);
        byte b = (byte)Math.Max(0, color.Value.B - 20);
        SetColor(resources, "DsAccentHoverColor", r, g, b);
        r = (byte)Math.Max(0, color.Value.R - 40);
        g = (byte)Math.Max(0, color.Value.G - 40);
        b = (byte)Math.Max(0, color.Value.B - 40);
        SetColor(resources, "DsAccentActiveColor", r, g, b);

        RecreateBrushes(resources);
        ForceVisualRefresh(this);
        _titleBarMover?.SetAccent(hex);
        ApplyWindowCaptionColor();
        UpdateThemeButtonStates(_currentTheme);
        UpdateAccentButtonStates(hex);
        UpdateBundleButtonStates(_currentBundle);
    }

    private static void SetColor(System.Windows.ResourceDictionary resources, string key, byte r, byte g, byte b)
    {
        resources[key] = System.Windows.Media.Color.FromRgb(r, g, b);
    }

    private static void SetColor(System.Windows.ResourceDictionary resources, string key, System.Windows.Media.Color color)
    {
        resources[key] = color;
    }

    /// <summary>Recrée tous les SolidColorBrush dans le dictionnaire avec les couleurs actuelles.</summary>
    private static void RecreateBrushes(System.Windows.ResourceDictionary resources)
    {
        var mappings = new[]
        {
            ("DsBackground", "DsBgColor"),
            ("DsSurface", "DsSurfaceColor"),
            ("DsPanel", "DsPanelColor"),
            ("DsBorder", "DsBorderColor"),
            ("DsBorderHover", "DsBorderHoverColor"),
            ("DsForeground", "DsForegroundColor"),
            ("DsTextLight", "DsTextLightColor"),
            ("DsMuted", "DsMutedColor"),
            ("DsAccent", "DsAccentColor"),
            ("DsAccentHover", "DsAccentHoverColor"),
            ("DsAccentActive", "DsAccentActiveColor"),
            ("DsSuccess", "DsSuccessColor"),
            ("DsDanger", "DsDangerColor"),
            ("DsWarning", "DsWarningColor"),
        };
        foreach (var (brushKey, colorKey) in mappings)
        {
            if (resources[colorKey] is System.Windows.Media.Color color)
            {
                resources[brushKey] = new System.Windows.Media.SolidColorBrush(color);
            }
        }
        if (resources["DsAccentColor"] is System.Windows.Media.Color accent)
        {
            resources["DsAccentSoft"] = new System.Windows.Media.SolidColorBrush(accent) { Opacity = 0.16 };
            resources["DsAccentForeground"] = GetAccentForeground(accent);
        }
    }

    private static Brush GetAccentForeground(Color color)
    {
        static double Linear(byte channel)
        {
            double value = channel / 255.0;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        double luminance = 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        return luminance > 0.179 ? Brushes.Black : Brushes.White;
    }

    /// <summary>Force le rafraîchissement complet de l'arbre visuel pour que DynamicResource se ré-évalue.</summary>
    private static void ForceVisualRefresh(System.Windows.DependencyObject root)
    {
        if (root == null) return;

        // Invalider tout l'arbre visuel
        InvalidateVisualTree(root);

        // Forcer la mise à jour du layout
        if (root is System.Windows.FrameworkElement fe)
        {
            fe.UpdateLayout();
        }

        // Rafraîchir la fenêtre principale
        var mainWindow = Application.Current.MainWindow;
        if (mainWindow != null && mainWindow != root)
        {
            mainWindow.InvalidateVisual();
            mainWindow.UpdateLayout();
        }
    }

    private static void InvalidateVisualTree(System.Windows.DependencyObject root)
    {
        if (root == null) return;
        int children = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < children; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.FrameworkElement fe)
            {
                fe.InvalidateVisual();
                fe.UpdateLayout();
            }
            InvalidateVisualTree(child);
        }
        if (root is System.Windows.FrameworkElement feRoot)
        {
            feRoot.InvalidateVisual();
            feRoot.UpdateLayout();
        }
    }

    /// <summary>Colore la barre de titre de la fenêtre (DWM) avec la couleur de fond de l'app (noir en thème sombre).</summary>
    private void ApplyWindowCaptionColor()
    {
        try
        {
            var brush = Application.Current.Resources["DsBackground"] as System.Windows.Media.SolidColorBrush;
            if (brush is null) return;
            var c = brush.Color;
            // COLORREF = 0x00BBGGR
            uint colorRef = (uint)(c.B << 16 | c.G << 8 | c.R);
            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref colorRef, sizeof(uint));
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref colorRef, sizeof(uint));
        }
        catch
        {
            // DWM non disponible ou ancienne version de Windows : on garde le thème système
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        var force = App.ForceExit;
        FileLog.Write("window", $"OnClosing appelé : ForceExit={force}, e.Cancel={e.Cancel}");
        if (!force)
        {
            e.Cancel = true;
            Hide();
            SetStatus(Loc.Get("Status_HiddenToTray"));
            FileLog.Write("window", "Fenêtre masquée (Hide) — processus reste en vie dans le tray");
            return;
        }
        FileLog.Write("window", "ForceExit=true — fermeture réelle de la fenêtre");
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        FileLog.Write("window", "OnClosed appelé — arrêt des timers et des ressources");
        _vdSyncTimer.Stop();
        _layoutCaptureTimer.Stop();
        _tray.Dispose();
        _virtualDesktops.Dispose();
        _store.Dispose();
        base.OnClosed(e);
        FileLog.Write("window", "OnClosed terminé — ressources libérées");
    }

    /// <summary>
    /// Charge le catalogue : fonds fournis (Assets près de l'exe) + fonds ajoutés par
    /// l'utilisateur (%LocalAppData%\DeskSphere\Wallpapers, persistants). En cas de nom
    /// identique, la version utilisateur masque la version fournie (dédoublonnage par nom).
    /// </summary>
    private void LoadAvailableWallpapers()
    {
        try
        {
            // Dossier Assets/Wallpapers à côté de l'exécutable (fonds fournis)
            var exeDir = Path.GetDirectoryName(AppContext.BaseDirectory) ?? AppContext.BaseDirectory;
            var bundledDir = Path.Combine(exeDir, "Assets", "Wallpapers");
            if (!Directory.Exists(bundledDir))
            {
                // Fallback : essayer depuis le répertoire de travail courant
                bundledDir = Path.Combine(Environment.CurrentDirectory, "Assets", "Wallpapers");
            }

            Directory.CreateDirectory(DeskPaths.WallpapersDir);

            // Dédoublonnage par nom de fichier : l'utilisateur d'abord (prioritaire).
            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in new[] { DeskPaths.WallpapersDir, bundledDir })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.GetFiles(dir, "*.*")
                    .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                             || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                             || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                             || f.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)))
                {
                    byName.TryAdd(Path.GetFileName(file), file);
                }
            }

            foreach (var file in byName.Values.OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase))
            {
                AvailableWallpapers.Add(new WallpaperItem
                {
                    DisplayName = Path.GetFileNameWithoutExtension(file),
                    FullPath = file
                });
            }

            FileLog.Write("wallpapers", $"{AvailableWallpapers.Count} fond(s) d'écran chargé(s) (fournis + utilisateur)");

            // Précharge les miniatures en arrière-plan : décodage à taille réduite
            // (cache WallpaperThumbs), assignées progressivement au fur et à mesure.
            // L'onglet s'ouvre alors immédiatement au lieu d'attendre le décodage
            // pleine résolution de toutes les images sur le thread UI.
            foreach (var item in AvailableWallpapers.ToList())
                PreloadWallpaperThumbnail(item);
        }
        catch (Exception ex)
        {
            FileLog.Write("wallpapers", $"Échec du chargement des fonds d'écran : {ex.Message}");
        }
    }

    /// <summary>Décode la miniature (cache WallpaperThumbs) en arrière-plan et l'assigne à l'item dès qu'elle est prête.</summary>
    private void PreloadWallpaperThumbnail(WallpaperItem item)
    {
        _ = Task.Run(async () =>
        {
            var thumb = WallpaperThumbs.GetOrCreate(item.FullPath, 400);
            if (thumb == null) return;
            await Dispatcher.InvokeAsync(
                () => item.Thumbnail = thumb, DispatcherPriority.Background);
        });
    }

    /// <summary>Ajoute un fond d'écran choisi dans l'explorateur : copie dans le dossier utilisateur, entrée au catalogue, miniature en cache.</summary>
    private void AddWallpaper_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.Get("Dialog_ChooseWallpaper"),
            Filter = Loc.Get("Dialog_ImageFilter"),
            Multiselect = false
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            Directory.CreateDirectory(DeskPaths.WallpapersDir);

            // Déjà dans le catalogue (même chemin) : rien à faire.
            if (AvailableWallpapers.Any(w => string.Equals(w.FullPath, dlg.FileName, StringComparison.OrdinalIgnoreCase)))
            {
                SetStatus(Loc.Get("Status_WallpaperAlreadyInCatalog"));
                return;
            }

            string dest = Path.Combine(DeskPaths.WallpapersDir, Path.GetFileName(dlg.FileName));
            if (!string.Equals(dlg.FileName, dest, StringComparison.OrdinalIgnoreCase))
            {
                // Nom déjà pris dans le dossier utilisateur : suffixe « (2) », « (3) »…
                if (File.Exists(dest))
                {
                    string name = Path.GetFileNameWithoutExtension(dest);
                    string ext = Path.GetExtension(dest);
                    int i = 2;
                    string candidate;
                    do { candidate = Path.Combine(DeskPaths.WallpapersDir, $"{name} ({i++}){ext}"); }
                    while (File.Exists(candidate));
                    dest = candidate;
                }
                File.Copy(dlg.FileName, dest, overwrite: false);
            }

            var item = new WallpaperItem
            {
                DisplayName = Path.GetFileNameWithoutExtension(dest),
                FullPath = dest
            };

            // Insertion triée par nom + retrait d'un éventuel doublon fourni de même nom.
            int idx = AvailableWallpapers.ToList()
                .FindIndex(w => string.Compare(w.DisplayName, item.DisplayName, StringComparison.OrdinalIgnoreCase) > 0);
            if (idx < 0) idx = AvailableWallpapers.Count;
            AvailableWallpapers.Insert(idx, item);
            for (int i = AvailableWallpapers.Count - 1; i >= 0; i--)
            {
                if (i != idx && string.Equals(AvailableWallpapers[i].DisplayName, item.DisplayName, StringComparison.OrdinalIgnoreCase))
                    AvailableWallpapers.RemoveAt(i);
            }

            PreloadWallpaperThumbnail(item);
            RefreshWallpaperBadge();
            SetStatus(Loc.Format("Status_WallpaperAddedFormat", item.DisplayName));
            FileLog.Write("wallpapers", $"Ajout utilisateur : {dest}");
        }
        catch (Exception ex)
        {
            SetStatus(Loc.Format("Status_WallpaperAddFailedFormat", ex.Message));
            FileLog.Write("wallpapers", $"Ajout échoué ({dlg.FileName}) : {ex.Message}");
        }
    }

    /// <summary>Menu « ⋮ » d'une miniature : renommage et suppression du fond d'écran (et de sa miniature en cache).</summary>
    private void WallpaperOptions_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // ne pas déclencher l'application du fond d'écran (bouton parent)
        if (sender is not Button btn || btn.Tag is not WallpaperItem item) return;

        var menu = new ContextMenu();
        var rename = new MenuItem { Header = Loc.Get("Common_Rename") };
        rename.Click += (_, _) => RenameWallpaper(item);
        menu.Items.Add(rename);
        menu.Items.Add(new Separator());
        var delete = new MenuItem { Header = Loc.Get("Common_Delete") };
        if (TryFindResource("DsDanger") is System.Windows.Media.Brush dangerBrush)
            delete.Foreground = dangerBrush;
        delete.Click += (_, _) => DeleteWallpaper(item);
        menu.Items.Add(delete);
        menu.PlacementTarget = btn;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>Petite fenêtre modale de saisie d'un nouveau nom (sans extension), pré-remplie avec le nom actuel.</summary>
    private string? PromptWallpaperName(string currentName)
    {
        var box = new TextBox { Text = currentName, MinWidth = 320 };
        if (TryFindResource("Ds.Input.Text") is Style textStyle) box.Style = textStyle;

        var ok = new Button { Content = Loc.Get("Common_Rename"), IsDefault = true, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 6) };
        if (TryFindResource("Ds.Button.Primary") is Style primaryStyle) ok.Style = primaryStyle;
        var cancel = new Button { Content = Loc.Get("Common_Cancel"), IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        if (TryFindResource("Ds.Button.Secondary") is Style secondaryStyle) cancel.Style = secondaryStyle;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);

        var label = new TextBlock { Text = Loc.Get("Wallpaper_RenamePromptLabel"), Margin = new Thickness(0, 0, 0, 8) };
        if (TryFindResource("DsForeground") is System.Windows.Media.Brush fg) label.Foreground = fg;

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(label);
        panel.Children.Add(box);
        panel.Children.Add(buttons);

        var win = new Window
        {
            Title = Loc.Get("Wallpaper_RenameTitle"),
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            Content = panel
        };
        if (TryFindResource("DsBackground") is System.Windows.Media.Brush bg) win.Background = bg;
        ok.Click += (_, _) => win.DialogResult = true;
        win.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };

        return win.ShowDialog() == true ? box.Text : null;
    }

    /// <summary>Renomme le fichier du fond d'écran (même dossier, même extension), met à jour profils et catalogue.</summary>
    private void RenameWallpaper(WallpaperItem item)
    {
        string oldPath = item.FullPath;
        string dir = Path.GetDirectoryName(oldPath) ?? "";
        string ext = Path.GetExtension(oldPath);
        string? newName;

        // Boucle de saisie : on redemande tant que le nom est invalide ou déjà pris.
        while (true)
        {
            string? input = PromptWallpaperName(item.DisplayName);
            if (input is null) return; // annulé

            newName = input.Trim().TrimEnd('.', ' ');
            if (newName.Length == 0)
            {
                MessageBox.Show(Loc.Get("Status_EmptyName"), Loc.Get("App_Name"), MessageBoxButton.OK, MessageBoxImage.Warning);
                continue;
            }
            if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                MessageBox.Show(Loc.Get("Dialog_InvalidChars"), Loc.Get("App_Name"), MessageBoxButton.OK, MessageBoxImage.Warning);
                continue;
            }
            if (string.Equals(newName, item.DisplayName, StringComparison.Ordinal))
                return; // inchangé
            if (AvailableWallpapers.Any(w => !ReferenceEquals(w, item) && string.Equals(w.DisplayName, newName, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(Loc.Format("Dialog_WallpaperExistsFormat", newName), Loc.Get("App_Name"), MessageBoxButton.OK, MessageBoxImage.Warning);
                continue;
            }
            string destCheck = Path.Combine(dir, newName + ext);
            if (!string.Equals(destCheck, oldPath, StringComparison.OrdinalIgnoreCase) && File.Exists(destCheck))
            {
                MessageBox.Show(Loc.Format("Dialog_FileExistsFormat", newName + ext), Loc.Get("App_Name"), MessageBoxButton.OK, MessageBoxImage.Warning);
                continue;
            }
            break;
        }

        string dest = Path.Combine(dir, newName + ext);
        try
        {
            // Renommage en changeant uniquement la casse : passage par un nom temporaire
            // (le système de fichiers Windows est insensible à la casse).
            if (string.Equals(dest, oldPath, StringComparison.OrdinalIgnoreCase))
            {
                string tmp = Path.Combine(dir, $".desksphere-rename-{Guid.NewGuid():N}{ext}");
                File.Move(oldPath, tmp);
                File.Move(tmp, dest);
            }
            else
            {
                File.Move(oldPath, dest);
            }
        }
        catch (Exception ex)
        {
            SetStatus(Loc.Format("Status_RenameFailedFormat", ex.Message));
            FileLog.Write("wallpapers", $"Renommage échoué ({oldPath} → {dest}) : {ex.Message}");
            return;
        }

        WallpaperThumbs.Delete(oldPath);

        // Profils qui utilisaient l'ancien chemin : pointeurs mis à jour.
        bool wasSelectedProfile = _selected is not null
            && string.Equals(_selected.WallpaperPath, oldPath, StringComparison.OrdinalIgnoreCase);
        foreach (var p in _store.ListProfiles())
        {
            if (string.Equals(p.WallpaperPath, oldPath, StringComparison.OrdinalIgnoreCase))
            {
                p.WallpaperPath = dest;
                _store.UpsertProfile(p);
            }
        }
        if (wasSelectedProfile)
        {
            _selected!.WallpaperPath = dest;
            WallpaperPathBox.Text = dest;
        }

        item.FullPath = dest;
        item.DisplayName = newName;

        // Réinsertion triée dans le catalogue.
        AvailableWallpapers.Remove(item);
        int idx = AvailableWallpapers.ToList()
            .FindIndex(w => string.Compare(w.DisplayName, item.DisplayName, StringComparison.OrdinalIgnoreCase) > 0);
        if (idx < 0) idx = AvailableWallpapers.Count;
        AvailableWallpapers.Insert(idx, item);

        PreloadWallpaperThumbnail(item);
        RefreshWallpaperBadge();
        SetStatus(Loc.Format("Status_WallpaperRenamedFormat", newName));
        FileLog.Write("wallpapers", $"Renommage : {oldPath} → {dest}");
    }

    private void DeleteWallpaper(WallpaperItem item)
    {
        var confirm = MessageBox.Show(
            Loc.Format("Dialog_DeleteWallpaperConfirmFormat", item.DisplayName),
            Loc.Get("App_Name"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            if (File.Exists(item.FullPath)) File.Delete(item.FullPath);
        }
        catch (Exception ex)
        {
            SetStatus(Loc.Format("Status_DeleteFailedFormat", ex.Message));
            return;
        }

        WallpaperThumbs.Delete(item.FullPath);
        AvailableWallpapers.Remove(item);

        // Retirer le fond des profils qui l'utilisaient (dont le profil sélectionné).
        bool wasSelectedProfile = _selected is not null
            && string.Equals(_selected.WallpaperPath, item.FullPath, StringComparison.OrdinalIgnoreCase);
        foreach (var p in _store.ListProfiles())
        {
            if (string.Equals(p.WallpaperPath, item.FullPath, StringComparison.OrdinalIgnoreCase))
            {
                p.WallpaperPath = null;
                _store.UpsertProfile(p);
            }
        }
        if (wasSelectedProfile) _selected!.WallpaperPath = null;

        RefreshWallpaperBadge();
        SetStatus(Loc.Format("Status_WallpaperDeletedFormat", item.DisplayName));
        FileLog.Write("wallpapers", $"Suppression : {item.FullPath}");
    }

    private void WallpaperThumbnail_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var path = button.Tag?.ToString();
        if (string.IsNullOrWhiteSpace(path)) return;

        // Applique immédiatement le fond d'écran au profil sélectionné (pas besoin de cliquer sur "Sauvegarder").
        WallpaperPathBox.Text = path;
        if (_selected is not null)
        {
            _selected.WallpaperPath = path;
            try { _store.UpsertProfile(_selected); }
            catch (Exception ex)
            {
                FileLog.Write("wallpapers", $"Échec persistance fond d'écran pour « {_selected.Name} » : {ex.Message}");
                SetStatus(Loc.Format("Status_WallpaperApplyFailedFormat", ex.Message));
                return;
            }
            _store.Audit("wallpaper.applied", JsonSerializer.Serialize(new { _selected.Id, _selected.Slug, path }));
            try { WallpaperService.SetForAllMonitors(path); }
            catch (Exception ex)
            {
                FileLog.Write("wallpapers", $"Échec application fond d'écran « {path} » : {ex.Message}");
                SetStatus(Loc.Format("Status_WallpaperSavedApplyFailedFormat", ex.Message));
                return;
            }
            SetStatus(Loc.Format("Status_WallpaperAppliedToProfileFormat", _selected.Name, Path.GetFileName(path)));
        }
        else
        {
            SetStatus(Loc.Format("Status_WallpaperSelectedNoProfileFormat", Path.GetFileName(path)));
        }
        FileLog.Write("wallpapers", $"Appliqué : {path}");

        // Met à jour la coche verte sur la miniature active
        RefreshWallpaperBadge();
    }

    /// <summary>Met à jour la coche verte sur la miniature correspondant au fond d'écran actif du profil sélectionné.</summary>
    private void RefreshWallpaperBadge()
    {
        string? active = _selected?.WallpaperPath;
        foreach (var w in AvailableWallpapers)
        {
            w.IsSelected = !string.IsNullOrWhiteSpace(active)
                && string.Equals(w.FullPath, active, StringComparison.OrdinalIgnoreCase);
        }
        UpdateCurrentWallpaperCard();
    }

    /// <summary>Remplit la card "Fond d'écran actuel" avec l'aperçu du profil sélectionné.</summary>
    private void UpdateCurrentWallpaperCard()
    {
        if (_selected is null)
        {
            CurrentWallpaperImage.Source = null;
            CurrentWallpaperName.Text = Loc.Get("Common_NoneProfile");
            CurrentWallpaperInfo.Text = "";
            return;
        }

        string? path = _selected.WallpaperPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            CurrentWallpaperImage.Source = null;
            CurrentWallpaperName.Text = Loc.Get("Common_NoneWallpaper");
            CurrentWallpaperInfo.Text = Loc.Get("Wallpaper_NoneForProfile");
            return;
        }

        try
        {
            // Aperçu 260×147 DIP : miniature décodée à 520 px (cache WallpaperThumbs)
            // au lieu du JPEG plein format.
            var bmp = WallpaperThumbs.GetOrCreate(path, 520);
            if (bmp == null) throw new InvalidDataException("Décodage impossible");
            CurrentWallpaperImage.Source = bmp;
            CurrentWallpaperName.Text = WallpaperItem.TruncateTitle(Path.GetFileName(path));
            CurrentWallpaperInfo.Text = path;
        }
        catch
        {
            CurrentWallpaperImage.Source = null;
            CurrentWallpaperName.Text = Loc.Get("Common_Error");
            CurrentWallpaperInfo.Text = Loc.Get("Wallpaper_PreviewFailed");
        }
    }
}

public class WallpaperItem : INotifyPropertyChanged
{
    private string _displayName = "";
    private string _fullPath = "";
    private bool _isSelected;
    private System.Windows.Media.Imaging.BitmapSource? _thumbnail;

    public string DisplayName
    {
        get => _displayName;
        set
        {
            if (_displayName == value) return;
            _displayName = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
        }
    }

    /// <summary>Titre affiché sous la miniature : toujours limité à 25 caractères (ellipse si tronqué).</summary>
    public string Title => TruncateTitle(_displayName);

    /// <summary>Limite un titre à 25 caractères affichés (« … » inclus quand il est tronqué).</summary>
    public static string TruncateTitle(string s) =>
        string.IsNullOrEmpty(s) || s.Length <= 25 ? s : s[..24] + "…";

    public string FullPath
    {
        get => _fullPath;
        set
        {
            if (_fullPath == value) return;
            _fullPath = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FullPath)));
        }
    }
    /// <summary>Miniature décodée à taille réduite (cache <see cref="WallpaperThumbs"/>),
    /// assignée en arrière-plan après le chargement pour ne pas bloquer l'ouverture de l'onglet.</summary>
    public System.Windows.Media.Imaging.BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (_thumbnail == value) return;
            _thumbnail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
    }
    /// <summary>Vrai quand ce fond d'écran est celui actuellement appliqué au profil sélectionné (affiche la coche verte).</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}
