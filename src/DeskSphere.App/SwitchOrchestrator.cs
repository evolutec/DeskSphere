using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeskSphere.Core;
using DeskSphere.Windows;

namespace DeskSphere.App;

/// <summary>
/// Switch transactionnel de profil (plan §5, modèle icônes corrigé en réel) :
/// mutex -> réparation legacy éventuelle -> scan catalogue (nouvelles icônes scopées
/// au profil encore actif) -> wallpaper -> staging des icônes DANS le dossier réellement
/// affiché par Explorer (le registre n'est plus redirigé par profil : Explorer ne
/// re-résoudrait pas le nouveau dossier sans redémarrage) -> bureau virtuel Windows
/// -> positions d'icônes -> automations.
/// </summary>
public sealed class SwitchOrchestrator
{
    private readonly DeskStore _store;
    private readonly VirtualDesktopService _virtualDesktops;
    private readonly AutomationRunner _runner;
    private readonly ITaskbarPinService _taskbarPinService;
    private readonly DesktopFolderService _folders = new();
    private readonly IconLayoutService _icons = new();
    private readonly IconVisibilityService _iconVisibility = new();
    private readonly Mutex _mutex;
    private readonly IntPtr _appWindowHandle;
    // Les captures différées tournent sur un thread de fond. Elles ne doivent ni lire
    // l'écran pendant le staging d'un autre profil, ni écrire après le début du switch.
    private readonly object _profileStateLock = new();
    private readonly object _switchRequestLock = new();
    private int _switchSeq; // invalidé à chaque nouvelle bascule : les réapplications différées des anciennes deviennent no-op
    private int _layoutSettlingSeq;
    private int _layoutCaptureBlocked;
    // File d'épinglages barre des tâches en arrière-plan (sérialisée, threadpool).
    // AVANT : UnpinManyAsync/PinManyAsync étaient consommés via GetAwaiter().GetResult()
    // sur le thread UI au milieu de la bascule → deadlock sync-over-async (les continuations
    // du service capturaient le contexte WPF et ne reprenaient jamais) : app gelée pour de
    // bon dès qu'une bascule appliquait des épinglages, tray comprise (même thread).
    private Task _taskbarPinTail = Task.CompletedTask;
    private readonly object _taskbarPinChainLock = new();

    public bool IsLayoutSettling => Volatile.Read(ref _layoutSettlingSeq) != 0;
    public bool IsLayoutCaptureBlocked => Volatile.Read(ref _layoutCaptureBlocked) != 0;
    public void AllowLayoutCapture()
    {
        lock (_switchRequestLock)
            if (!IsLayoutSettling) Volatile.Write(ref _layoutCaptureBlocked, 0);
    }

    public void BlockLayoutCapture()
    {
        lock (_switchRequestLock)
            if (!IsLayoutSettling) Volatile.Write(ref _layoutCaptureBlocked, int.MaxValue);
    }

    public IconSyncResult SetActiveIconVisibility(DesktopProfile profile, string itemKey, bool visible)
    {
        int seq;
        lock (_switchRequestLock)
        {
            seq = Interlocked.Increment(ref _switchSeq);
            Volatile.Write(ref _layoutSettlingSeq, seq);
            Volatile.Write(ref _layoutCaptureBlocked, seq);
        }

        bool locked = false;
        try { locked = _mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { locked = true; }
        if (!locked)
        {
            Interlocked.CompareExchange(ref _layoutSettlingSeq, 0, seq);
            throw new InvalidOperationException("Une autre bascule est en cours ; réessayez.");
        }

        try
        {
            _icons.WaitForRestoration();
            lock (_profileStateLock)
            {
                if (Volatile.Read(ref _switchSeq) != seq || _store.GetMeta("activeProfileId") != profile.Id)
                    throw new InvalidOperationException("Le profil actif a changé ; réessayez.");

                _store.SetIconVisibility(profile.Id, itemKey, visible);
                var sync = _iconVisibility.ReconcileProfile(_store, profile);
                string? displayed = _folders.GetCurrentDesktopFolder();
                if (displayed is not null) _folders.RefreshDesktopView(displayed);
                var layout = _store.LoadVisibleIconLayout(profile.Id);
                if (layout.Count > 0)
                {
                    Guid? desktop = profile.VirtualDesktopGuid;
                    if (desktop is null && _virtualDesktops.TryGetCurrentDesktopId(out Guid current))
                        desktop = current;
                    ScheduleLayoutRestore(profile.Id, profile.Name, desktop, layout, seq);
                }
                else
                {
                    Interlocked.CompareExchange(ref _layoutCaptureBlocked, 0, seq);
                    Interlocked.CompareExchange(ref _layoutSettlingSeq, 0, seq);
                }
                return sync;
            }
        }
        catch
        {
            Interlocked.CompareExchange(ref _layoutSettlingSeq, 0, seq);
            throw;
        }
        finally { _mutex.ReleaseMutex(); }
    }

    public SwitchOrchestrator(DeskStore store, VirtualDesktopService virtualDesktops, AutomationRunner runner, ITaskbarPinService taskbarPinService, IntPtr appWindowHandle)
    {
        _store = store;
        _virtualDesktops = virtualDesktops;
        _runner = runner;
        _taskbarPinService = taskbarPinService;
        _appWindowHandle = appWindowHandle;
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? "unknown";
        _mutex = new Mutex(initiallyOwned: false, $"Local\\DeskSphere.Switch.{sid}");
    }

    /// <summary>
    /// Met une opération d'épinglage barre des tâches dans la file d'arrière-plan sérialisée.
    /// Best-effort et non bloquante : la bascule n'attend jamais PowerShell (1-3 s par
    /// opération) et l'ordre unpin(sortant) → pin(cible) est préservé par la chaîne.
    /// </summary>
    private void QueueTaskbarPinOperation(Func<Task<PinResult>> operation, string context)
    {
        lock (_taskbarPinChainLock)
        {
            var previous = _taskbarPinTail;
            _taskbarPinTail = RunQueuedTaskbarPinAsync(previous, operation, context);
        }
    }

    private static async Task RunQueuedTaskbarPinAsync(Task previous, Func<Task<PinResult>> operation, string context)
    {
        try { await previous.ConfigureAwait(false); }
        catch { /* la chaîne ne doit jamais casser : une opération avortée n'empêche pas les suivantes */ }

        try
        {
            var res = await operation().ConfigureAwait(false);
            if (!res.Success) FileLog.Write("switch", $"{context} : {res.Message}");
        }
        catch (Exception ex) { FileLog.Write("switch", $"{context} échoué : {ex.Message}"); }
    }

    /// <param name="captureLayout">
    /// true (bascule initiée par l'app : l'écran montre encore le profil sortant, sa capture
    /// est fiable) ; false pour les bascules déclenchées par un changement de bureau virtuel
    /// Windows EXTERNE — dans ce cas Explorer a déjà présenté la vue du bureau entrant quand
    /// on capture, et enregistrer ses positions pour le profil sortant corrompait son layout
    /// (bug réel : capture 16 ms après la détection). La capture continue de MainWindow
    /// persiste les arrangements avant la bascule.
    /// </param>
    public bool SwitchTo(DesktopProfile profile, bool captureLayout = true)
    {
        // Invalider les restaurations longues dès la demande (avant l'attente du mutex) :
        // elles ne doivent pas continuer à déplacer les icônes du bureau précédent.
        int seq;
        bool previousLayoutSettling;
        bool previousCaptureBlocked;
        lock (_switchRequestLock)
        {
            seq = Interlocked.Increment(ref _switchSeq);
            previousLayoutSettling = Interlocked.Exchange(ref _layoutSettlingSeq, seq) != 0;
            previousCaptureBlocked = Interlocked.Exchange(ref _layoutCaptureBlocked, seq) != 0;
        }
        bool locked = false;
        try { locked = _mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { locked = true; /* un switch précédent a crashé : on reprend proprement */ }
        if (!locked)
        {
            Interlocked.CompareExchange(ref _layoutSettlingSeq, 0, seq);
            FileLog.Write("switch", $"Switch refusé (verrou déjà pris) : {profile.Name}");
            return false;
        }

        try
        {
            lock (_profileStateLock)
                return SwitchToLocked(profile, captureLayout && !previousLayoutSettling && !previousCaptureBlocked, captureLayout, seq);
        }
        finally
        {
            _mutex.ReleaseMutex();
        }
    }

    /// <summary>
    /// Répare un état hérité de l'ancien modèle : le registre Bureau pointe encore sur un
    /// dossier de profil %LOCALAPPDATA%\DeskSphere\Desktops\{slug}. Explorer affiche alors
    /// l'ancien dossier résolu à l'ouverture de session (les icônes décochées restent visibles),
    /// et tout staging dans le dossier de profil serait invisible. On remet le registre sur
    /// le dossier d'origine sauvegardé (META) puis on redémarre Explorer une seule fois.
    /// Retourne true si une réparation (avec redémarrage Explorer) a eu lieu.
    /// </summary>
    public bool RepairLegacyDesktopFolder()
    {
        string? current = _folders.GetCurrentDesktopFolder();
        if (current is null) return false;

        if (!DesktopFolderService.IsDeskSphereProfileFolder(current))
        {
            EnsureOriginalFolderSaved(current);
            return false;
        }

        string? saved = _store.GetMeta("desktopFolder.beforeFirstSwitch");
        string target;
        if (!string.IsNullOrWhiteSpace(saved) &&
            !DesktopFolderService.IsDeskSphereProfileFolder(saved) &&
            Directory.Exists(saved))
        {
            target = saved;
        }
        else
        {
            target = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");
            FileLog.Write("switch", $"Aucun dossier d'origine sauvegardé exploitable : retour au dossier classique {target}");
        }

        Directory.CreateDirectory(target);
        if (!_folders.TrySetDesktopFolder(target, force: true))
        {
            FileLog.Write("switch", $"Réparation legacy impossible (registre non écrit) : cible {target}");
            return false;
        }
        _store.SetMeta("desktopFolder.beforeFirstSwitch", target);
        FileLog.Write("switch", $"État legacy réparé : registre Bureau {current} -> {target} (redémarrage Explorer)");
        _store.Audit("folder.legacyRepaired", JsonSerializer.Serialize(new { from = current, to = target }));
        DesktopFolderService.RestartExplorer();
        return true;
    }

    private void EnsureOriginalFolderSaved(string currentFolder)
    {
        if (_store.GetMeta("desktopFolder.beforeFirstSwitch") is null &&
            !DesktopFolderService.IsDeskSphereProfileFolder(currentFolder))
            _store.SetMeta("desktopFolder.beforeFirstSwitch", currentFolder);
    }

    private bool SwitchToLocked(DesktopProfile profile, bool captureOutgoing, bool switchVirtualDesktop, int seq)
    {
        try
        {
            EnsureProfileFolder(profile);

            // 0) AVANT tout changement : mémoriser les positions actuelles pour le profil
            // encore actif. C'est ce qui fait que chaque profil retrouve SA disposition
            // (l'utilisateur range ses icônes une fois, la capture se fait à chaque bascule).
            // Sauf bascule externe (Ctrl+Win+Flèches) : voir SwitchTo(captureLayout).
            if (captureOutgoing) CaptureLayoutForActiveProfile();

            // 0bis) État hérité éventuel : le registre ne doit JAMAIS pointer sur un dossier de profil.
            RepairLegacyDesktopFolder();
            string? displayedFolder = _folders.GetCurrentDesktopFolder()
                ?? _store.GetMeta("desktopFolder.beforeFirstSwitch");
            if (displayedFolder is not null) EnsureOriginalFolderSaved(displayedFolder);

            // Scan AVANT bascule : une icône créée sur le bureau appartient au profil encore
            // actif (meta activeProfileId) — elle sera donc cachée chez la cible si non cochée chez elle.
            string? previousActiveId = _store.GetMeta("activeProfileId");
            if (string.IsNullOrWhiteSpace(previousActiveId)) previousActiveId = null;
            try { _iconVisibility.ScanCatalog(_store, previousActiveId); }
            catch (Exception ex) { FileLog.Write("switch", $"Scan catalogue ignoré : {ex.Message}"); }

            // Désépingler les pins du profil sortant en arrière-plan (best-effort, sérialisé
            // avant le pin du profil cible via la même file). JAMAIS d'attente synchrone ici :
            // SwitchTo tourne sur le thread UI, un GetAwaiter().GetResult() deadloquait l'app.
            if (!string.IsNullOrWhiteSpace(previousActiveId))
            {
                var previous = _store.GetProfile(previousActiveId);
                if (previous is not null && previous.PinnedTaskbarItems.Count > 0)
                {
                    var toUnpin = previous.PinnedTaskbarItems.ToList();
                    string previousName = previous.Name;
                    QueueTaskbarPinOperation(
                        () => _taskbarPinService.UnpinManyAsync(toUnpin),
                        $"Désépinglage taskbar {previousName}");
                }
            }

            if (switchVirtualDesktop && profile.VirtualDesktopGuid is { } vdGuid)
            {
                bool alreadyCurrent = _virtualDesktops.TryGetCurrentDesktopId(out Guid current) && current == vdGuid;
                FileLog.Write("switch", $"Tentative switch bureau virtuel vers {profile.Name} (cible {vdGuid}, déjà courant={alreadyCurrent})");
                if (!alreadyCurrent && !_virtualDesktops.TrySwitchTo(vdGuid))
                {
                    FileLog.Write("switch", $"ÉCHEC TrySwitchTo vers {vdGuid} pour {profile.Name}");
                    throw new InvalidOperationException($"Impossible de basculer vers le bureau virtuel lié à {profile.Name}.");
                }
                if (!alreadyCurrent)
                {
                    FileLog.Write("switch", $"Bureau virtuel Windows basculé : {profile.Name} (cible {vdGuid})");
                    // Déplacer la fenêtre de DeskSphere sur le bureau virtuel cible pour qu'elle
                    // suive l'utilisateur sur ce bureau.
                    if (_appWindowHandle != IntPtr.Zero)
                    {
                        bool moved = _virtualDesktops.TryMoveWindowToDesktop(_appWindowHandle, vdGuid);
                        FileLog.Write("switch", $"Déplacement fenêtre app vers bureau {vdGuid} : {(moved ? "OK" : "ÉCHEC")}");
                    }
                }
            }
            else if (!switchVirtualDesktop && profile.VirtualDesktopGuid is not null)
            {
                FileLog.Write("switch", $"Bascule externe : bureau virtuel déjà courant, aucun SwitchDesktop redondant pour {profile.Name}");
            }

            // 1) Fond d'écran du profil. Windows n'a qu'UN fond global (aucun par profil ni
            // par bureau virtuel via IDesktopWallpaper) : on le réapplique à chaque switch.
            // Profil SANS fond : restauration du fond d'origine capturé avant la première
            // application DeskSphere — sinon le fond du profil précédent reste affiché sur
            // tous les profils (bug rapporté par l'utilisateur).
            try { ApplyProfileWallpaper(profile); }
            catch (Exception ex) { FileLog.Write("switch", $"Wallpaper {profile.Name} échoué : {ex.Message}"); }

            // 2) Staging des icônes dans le dossier RÉELLEMENT affiché (registre inchangé) :
            // Explorer voit les fichiers partir/revenir en direct. Le dossier de profil
            // Desktops\{slug} ne sert plus que d'héritage/source externe.
            var sync = _iconVisibility.ReconcileProfile(_store, profile);
            if (displayedFolder is not null) _folders.RefreshDesktopView(displayedFolder);
            if (sync.StagedShown > 0 || sync.StagedHidden > 0 || sync.Unavailable > 0)
                FileLog.Write("switch", $"Icônes {profile.Name} : {sync.Detail}");

            // 4) Charger le layout ici, mais restaurer hors du thread WPF. Restore surveille
            // Explorer plusieurs secondes et dort entre les vérifications; exécuté ici, il
            // bloquait les timers de synchro et laissait une bascule suivante traiter la
            // mauvaise vue. La tâche est annulable dès qu'un nouveau switch est demandé.
            IReadOnlyList<IconLayoutItem> targetLayout = Array.Empty<IconLayoutItem>();
            try { targetLayout = _store.LoadVisibleIconLayout(profile.Id); }
            catch (Exception ex) { FileLog.Write("switch", $"Lecture des positions {profile.Name} ignorée : {ex.Message}"); }

            // 5) Automatisations liées au changement de profil
            _runner.RunDesktopSwitchRules(profile);

            _store.SetMeta("activeProfileId", profile.Id);
            _store.Audit("switch.ok", JsonSerializer.Serialize(new { profile.Id, profile.Name }));
            FileLog.Write("switch", $"OK -> {profile.Name}");

            // Épingler les pins du profil cible en arrière-plan (best-effort ; un pin déjà
            // présent est mis à jour en place). Même file que l'unpin sortant : l'ordre est
            // garanti, la bascule ne bloque jamais sur PowerShell.
            if (profile.PinnedTaskbarItems.Count > 0)
            {
                var toPin = profile.PinnedTaskbarItems.ToList();
                string targetName = profile.Name;
                QueueTaskbarPinOperation(
                    () => _taskbarPinService.PinManyAsync(toPin),
                    $"Épinglage taskbar {targetName}");
            }

            if (targetLayout.Count > 0)
            {
                Guid? expectedDesktop = profile.VirtualDesktopGuid;
                if (expectedDesktop is null && _virtualDesktops.TryGetCurrentDesktopId(out Guid currentDesktop))
                    expectedDesktop = currentDesktop;
                ScheduleLayoutRestore(profile.Id, profile.Name, expectedDesktop, targetLayout, seq);
            }
            else
            {
                Interlocked.CompareExchange(ref _layoutCaptureBlocked, 0, seq);
                Interlocked.CompareExchange(ref _layoutSettlingSeq, 0, seq);
            }
            return true;
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref _layoutSettlingSeq, 0, seq);
            // Pas de rollback registre : le dossier affiché n'est plus jamais redirigé.
            // Les étapes déjà jouées (wallpaper/staging) sont rejouables/idempotentes.
            _store.Audit("switch.error", JsonSerializer.Serialize(new { profile.Id, profile.Name, error = ex.Message }));
            FileLog.Write("switch", $"ÉCHEC {profile.Name} : {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Les restaurations immédiate et différées sont sérialisées et la capture est suspendue
    /// jusqu'à la confirmation de la dernière restauration.
    /// </summary>
    private void ScheduleLayoutRestore(
        string profileId,
        string profileName,
        Guid? expectedVirtualDesktop,
        IReadOnlyList<IconLayoutItem> layout,
        int seq)
    {
        bool IsReadyOrAborted(out bool aborted)
        {
            aborted = Volatile.Read(ref _switchSeq) != seq;
            if (aborted) return false;
            lock (_profileStateLock)
            {
                aborted = Volatile.Read(ref _switchSeq) != seq ||
                    !string.Equals(_store.GetMeta("activeProfileId"), profileId, StringComparison.Ordinal);
                if (aborted) return false;
                return expectedVirtualDesktop is null ||
                    (_virtualDesktops.TryGetCurrentDesktopId(out Guid current) && current == expectedVirtualDesktop.Value);
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var started = DateTime.UtcNow;
                var deadline = started.AddSeconds(12);
                bool ready = false;
                while (DateTime.UtcNow < deadline)
                {
                    if (IsReadyOrAborted(out bool aborted)) { ready = true; break; }
                    if (aborted) return;
                    await Task.Delay(100).ConfigureAwait(false);
                }
                if (!ready)
                {
                    FileLog.Write("switch", $"Restauration {profileName} abandonnée : bureau virtuel cible non confirmé");
                    return;
                }
                foreach (int delaySeconds in new[] { 0, 5, 12 })
                {
                    var remaining = started.AddSeconds(delaySeconds) - DateTime.UtcNow;
                    if (remaining > TimeSpan.Zero) await Task.Delay(remaining).ConfigureAwait(false);
                    if (!IsReadyOrAborted(out _)) return;
                    int placed = _icons.Restore(layout, () => !IsReadyOrAborted(out _));
                    FileLog.Write("switch", $"Positions {profileName} (+{delaySeconds}s) : {placed}/{layout.Count} restaurées");
                    if (delaySeconds == 12 && placed == layout.Count && IsReadyOrAborted(out _))
                        Interlocked.CompareExchange(ref _layoutCaptureBlocked, 0, seq);
                }
            }
            catch (Exception ex) { FileLog.Write("switch", $"Restauration des positions {profileName} échouée : {ex.Message}"); }
            finally
            {
                if (Interlocked.CompareExchange(ref _layoutSettlingSeq, 0, seq) == seq &&
                    Volatile.Read(ref _layoutCaptureBlocked) == seq)
                    FileLog.Write("switch", $"Positions de {profileName} non restaurées ; capture automatique suspendue.");
            }
        });
    }

    /// <summary>
    /// Snapshot des positions visibles, stocké pour le profil encore actif (META).
    /// Jamais d'écrasement par un snapshot vide (Explorer pas prêt) : on ne remplace
    /// la disposition mémorisée que par une lecture non vide.
    /// </summary>
    private void CaptureLayoutForActiveProfile()
    {
        try
            {
                string? activeId = _store.GetMeta("activeProfileId");
                if (string.IsNullOrWhiteSpace(activeId)) return;
                var outgoing = _store.GetProfile(activeId);
                if (outgoing is null || outgoing.DeletedAt is not null) return;
                if (outgoing.VirtualDesktopGuid is Guid expectedDesktop &&
                    (!_virtualDesktops.TryGetCurrentDesktopId(out Guid currentDesktop) || currentDesktop != expectedDesktop))
                {
                    FileLog.Write("switch", $"Capture des positions {outgoing.Name} ignorée : bureau virtuel non confirmé");
                    return;
                }
                if (!_icons.AreLayoutMonitorsAvailable(_store.LoadIconLayout(outgoing.Id)))
                {
                    FileLog.Write("switch", $"Capture des positions {outgoing.Name} ignorée : écran mémorisé indisponible");
                    return;
                }
                var items = _icons.SnapshotAuto();
                if (items.Count == 0) return;
                if (_icons.IsAutoArrangeOn())
                {
                    FileLog.Write("switch", $"Capture des positions {outgoing.Name} ignorée : 'Réorganiser automatiquement' actif");
                    return;
                }
                if (items.GroupBy(i => i.ItemName, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
                {
                    FileLog.Write("switch", $"Capture des positions {outgoing.Name} ignorée : noms d'icônes non uniques");
                    return;
                }
                // Garde-fou strict : un seul nom étranger indique que la vue Explorer est déjà
                // mélangée avec un autre profil. Ne jamais enregistrer un snapshot partiel dans
                // le layout sortant, sinon les identités peuvent échanger leurs coordonnées.
                var expected = _store.ExpectedSnapshotNames(outgoing.Id);
                var saved = _store.LoadIconLayout(outgoing.Id);
                var savedNames = saved.Select(i => i.ItemName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var foreign = items.FirstOrDefault(i => !expected.Contains(i.ItemName) && !savedNames.Contains(i.ItemName));
                if (foreign is not null)
                {
                    int foreignCount = items.Count(i => !expected.Contains(i.ItemName) && !savedNames.Contains(i.ItemName));
                    FileLog.Write("switch", $"Capture des positions {outgoing.Name} ignorée (vue mixte : {foreignCount} icônes étrangères)");
                    return;
                }
                if (!IconLayoutCapture.ContainsExpectedSavedItems(items, saved, expected))
                {
                    FileLog.Write("switch", $"Capture des positions {outgoing.Name} ignorée : vue incomplète");
                    return;
                }
                if (outgoing.VirtualDesktopGuid is Guid expectedVd &&
                    (!_virtualDesktops.TryGetCurrentDesktopId(out Guid current) || current != expectedVd))
                {
                    FileLog.Write("switch", $"Capture des positions {outgoing.Name} annulée : bureau virtuel changé pendant la lecture");
                    return;
                }
                _store.SaveVisibleIconLayout(outgoing.Id, items);
                FileLog.Write("switch", $"Positions {outgoing.Name} mémorisées ({items.Count})");
            }
            catch (Exception ex)
            {
                FileLog.Write("switch", $"Capture des positions ignorée : {ex.Message}");
            }
        }

    /// <summary>
    /// Applique le fond d'écran du profil cible (global Windows, réappliqué à chaque switch).
    /// Capture au passage le fond d'origine (META « wallpaper.beforeFirstSwitch ») avant la
    /// première application, uniquement si le fond courant n'appartient à aucun profil
    /// (sur une installation existante, le fond courant est déjà celui d'un profil : le
    /// capturer comme « origine » cementerait le bug au lieu de le corriger).
    /// Profil sans fond (ou fichier disparu) : repli sur le fond d'origine capturé ;
    /// sans origine capturée, le fond courant est laissé tel quel (journalisé).
    /// </summary>
    private void ApplyProfileWallpaper(DesktopProfile profile)
    {
        string? current = WallpaperService.TryGetCurrent("");

        // Determine the target wallpaper for this profile
        string? target = null;
        if (!string.IsNullOrWhiteSpace(profile.WallpaperPath) && File.Exists(profile.WallpaperPath))
        {
            target = profile.WallpaperPath;
        }
        else if (!string.IsNullOrWhiteSpace(_store.GetMeta("wallpaper.beforeFirstSwitch")) &&
                 File.Exists(_store.GetMeta("wallpaper.beforeFirstSwitch")!))
        {
            // Fall back to the original wallpaper captured before first switch
            target = _store.GetMeta("wallpaper.beforeFirstSwitch");
        }
        else
        {
            // No specific wallpaper for this profile and no original captured: use current (leave unchanged)
            FileLog.Write("switch", $"Pas de fond d'écran pour {profile.Name} : fond courant laissé tel quel");
            return;
        }

        // Capture the "before first switch" wallpaper on the first switch when the current wallpaper
        // doesn't belong to any profile (prevents cementing the bug where the current profile's wallpaper
        // becomes permanent across all switches)
        if (string.IsNullOrWhiteSpace(_store.GetMeta("wallpaper.beforeFirstSwitch")) &&
            !string.IsNullOrWhiteSpace(current) && File.Exists(current) &&
            !_store.ListProfiles().Any(p => string.Equals(p.WallpaperPath, current, StringComparison.OrdinalIgnoreCase)))
        {
            _store.SetMeta("wallpaper.beforeFirstSwitch", current);
            FileLog.Write("switch", $"Fond d'origine capturé : {current}");
        }

        if (target is null) return; // garde-fou analyse de nullité (branches ci-dessus retournent déjà)

        // Always apply the target wallpaper when switching profiles,
        // unless it's the same as the current wallpaper
        if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase)) return;
        WallpaperService.SetForAllMonitors(target);
    }

    private void EnsureProfileFolder(DesktopProfile profile)
    {
        string folder = string.IsNullOrWhiteSpace(profile.DesktopFolderPath)
            ? DeskPaths.DesktopFolderForSlug(profile.Slug)
            : profile.DesktopFolderPath;
        Directory.CreateDirectory(folder);
        if (string.IsNullOrWhiteSpace(profile.DesktopFolderPath))
        {
            profile.DesktopFolderPath = folder;
            _store.UpsertProfile(profile);
        }
    }
}
