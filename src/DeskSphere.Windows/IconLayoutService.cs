using System.Runtime.InteropServices;
using DeskSphere.Core;

namespace DeskSphere.Windows;

/// <summary>
/// Positions des icônes du bureau via le SysListView32 d'Explorer
/// (Progman -> SHELLDLL_DefView -> SysListView32), cross-process par mémoire distante.
///
/// Réalité (plan §2.5) : Explorer possède la grille ; si "Réorganiser automatiquement"
/// est actif, la restauration est sans effet et on le signale (Degraded). AUCUN handle
/// n'est conservé entre opérations : redémarrage d'Explorer = re-découverte.
///
/// ATTENTION phase 0 : à valider sur la matrice de builds (noms via LVM_GETITEMTEXTW
/// en mémoire distante). Échecs possibles = snapshot vide, jamais un crash propagé.
/// </summary>
public sealed class IconLayoutService
{
    /// <summary>Sérialise Restore/RestoreSingle : deux restaurations concurrentes (switch courant + réapplication différée d'un switch précédent) ne doivent jamais déplacer des icônes en même temps.</summary>
    private static readonly object RestoreLock = new();
    private readonly Func<IntPtr>? _desktopListViewOverride;

    public IconLayoutService() { }

    internal IconLayoutService(Func<IntPtr> desktopListView) => _desktopListViewOverride = desktopListView;

    private const uint LvmFirst = 0x1000;
    private const uint LvmGetItemCount = LvmFirst + 4;
    private const uint LvmGetItemTextW = LvmFirst + 115;
    private const uint LvmGetItemPosition = LvmFirst + 16;
    private const uint LvmSetItemPosition = LvmFirst + 15;
    private const int LvsAutoArrange = 0x0100;
    private const int GwlStyle = -16;

    private const uint ProcessVmOperation = 0x0008;
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessVmWrite = 0x0020;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Point { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Device;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClientToScreen(IntPtr window, ref Point point);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LvItemW
    {
        public uint Mask;
        public int IItem;
        public int ISubItem;
        public uint State;
        public uint StateMask;
        public IntPtr PszText;
        public int CchTextMax;
        public int IImage;
        public IntPtr LParam;
        public int IIndent;
        public int IGroupId;
        public uint CColumns;
        public IntPtr PuColumns;
        public IntPtr PiColFmt; // LVITEMW.p[2] selon version : pointeur unique suffisant pour GETITEMTEXT (champs lus <= CchTextMax)
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindow(string className, string? windowName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string className, string? windowName);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, UIntPtr size, uint allocationType, uint protect);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, UIntPtr size, uint freeType);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr baseAddress, byte[] buffer, int size, out IntPtr bytesRead);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr process, IntPtr baseAddress, byte[] buffer, int size, out IntPtr bytesWritten);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>Retrouve le SysListView32 du bureau ; IntPtr.Zero si Explorer n'est pas prêt.</summary>
    public IntPtr FindDesktopListView()
    {
        if (_desktopListViewOverride is not null) return _desktopListViewOverride();
        var progman = FindWindow("Progman", null);
        if (progman == IntPtr.Zero) return IntPtr.Zero;
        var defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (defView == IntPtr.Zero) return IntPtr.Zero;
        return FindWindowEx(defView, IntPtr.Zero, "SysListView32", "FolderView");
    }

    /// <summary>True si 'Réorganiser automatiquement' est actif : Explorer impose alors sa grille (x=0…), toute capture enregistrerait SES positions au lieu de celles de l'utilisateur (corruption réelle des layouts, 11/12).</summary>
    public bool IsAutoArrangeOn()
    {
        var lv = FindDesktopListView();
        return lv != IntPtr.Zero && IsAutoArrangeEnabled(lv);
    }

    public bool IsAutoArrangeEnabled(IntPtr listView) =>
        listView != IntPtr.Zero && (GetWindowLong(listView, GwlStyle) & LvsAutoArrange) != 0;

    public FeatureStatus GetStatus()
    {
        var lv = FindDesktopListView();
        if (lv == IntPtr.Zero)
            return new FeatureStatus("Icônes (SysListView32)", FeatureState.Degraded, "Liste du bureau introuvable (Explorer en cours de démarrage ?)");
        return IsAutoArrangeEnabled(lv)
            ? new FeatureStatus("Icônes (SysListView32)", FeatureState.Degraded, "'Réorganiser automatiquement' actif : restauration sans effet, désactiver dans le menu contextuel du bureau")
            : new FeatureStatus("Icônes (SysListView32)", FeatureState.Supported, "Snapshot/restauration disponibles");
    }

    /// <summary>
    /// Lit nom + position de chaque icône. Le nom exige une mémoire distante dans le
    /// processus Explorer (LVM_GETITEMTEXTW pointe dans l'espace d'adressage d'Explorer).
    /// En cas d'échec d'ouverture du processus, retourne une liste vide (dégradé, pas d'exception).
    /// </summary>
    public IReadOnlyList<IconLayoutItem> Snapshot(string monitorId, int dpi)
    {
        var listView = FindDesktopListView();
        if (listView == IntPtr.Zero) return Array.Empty<IconLayoutItem>();
        return SnapshotFromView(listView, monitorId, dpi, FindDesktopListView);
    }

    internal IReadOnlyList<IconLayoutItem> SnapshotFromView(
        IntPtr listView, string monitorId, int dpi, Func<IntPtr> currentView)
    {
        var result = new List<IconLayoutItem>();

        int count = (int)SendMessage(listView, LvmGetItemCount, IntPtr.Zero, IntPtr.Zero);
        if (count <= 0) return result;

        GetWindowThreadProcessId(listView, out uint pid);
        var process = OpenProcess(ProcessVmOperation | ProcessVmRead | ProcessVmWrite | ProcessQueryInformation, false, pid);
        if (process == IntPtr.Zero) return result;

        IntPtr remoteItem = IntPtr.Zero, remoteText = IntPtr.Zero, remotePoint = IntPtr.Zero;
        try
        {
            int itemSize = Marshal.SizeOf<LvItemW>();
            remoteItem = VirtualAllocEx(process, IntPtr.Zero, (UIntPtr)itemSize, MemCommit | MemReserve, PageReadWrite);
            remoteText = VirtualAllocEx(process, IntPtr.Zero, (UIntPtr)(260 * 2), MemCommit | MemReserve, PageReadWrite);
            remotePoint = VirtualAllocEx(process, IntPtr.Zero, (UIntPtr)Marshal.SizeOf<Point>(), MemCommit | MemReserve, PageReadWrite);
            if (remoteItem == IntPtr.Zero || remoteText == IntPtr.Zero || remotePoint == IntPtr.Zero) return result;

            for (int i = 0; i < count; i++)
            {
                // Nom de l'item (mémoire distante, voir ReadItemName)
                string name = ReadItemName(listView, process, remoteItem, remoteText, i);

                // Position de l'item
                if (name == $"#{i}" || SendMessage(listView, LvmGetItemPosition, (IntPtr)i, remotePoint) == IntPtr.Zero)
                {
                    FileLog.Write("icons", $"Snapshot abandonné : lecture de l'icône {i} impossible");
                    return Array.Empty<IconLayoutItem>();
                }
                var ptBytes = new byte[Marshal.SizeOf<Point>()];
                if (ReadProcessMemory(process, remotePoint, ptBytes, ptBytes.Length, out var bytesRead) &&
                    bytesRead.ToInt64() == ptBytes.Length)
                {
                    IntPtr ptPtr = Marshal.AllocHGlobal(ptBytes.Length);
                    try
                    {
                        Marshal.Copy(ptBytes, 0, ptPtr, ptBytes.Length);
                        var pt = Marshal.PtrToStructure<Point>(ptPtr);
                        result.Add(new IconLayoutItem(name, monitorId, dpi, pt.X, pt.Y));
                    }
                    finally { Marshal.FreeHGlobal(ptPtr); }
                }
                else
                {
                    FileLog.Write("icons", $"Snapshot abandonné : position de l'icône {i} illisible");
                    return Array.Empty<IconLayoutItem>();
                }
            }
        }
        catch (Exception ex)
        {
            FileLog.Write("icons", $"Snapshot interrompu : {ex.Message}");
            return Array.Empty<IconLayoutItem>();
        }
        finally
        {
            if (remoteItem != IntPtr.Zero) VirtualFreeEx(process, remoteItem, UIntPtr.Zero, MemRelease);
            if (remoteText != IntPtr.Zero) VirtualFreeEx(process, remoteText, UIntPtr.Zero, MemRelease);
            if (remotePoint != IntPtr.Zero) VirtualFreeEx(process, remotePoint, UIntPtr.Zero, MemRelease);
            CloseHandle(process);
        }
        var indices = SnapshotNameIndex(listView, out var duplicateName);
        if (currentView() != listView || duplicateName is not null || indices.Count != result.Count ||
            result.Where((item, index) => !indices.TryGetValue(item.ItemName, out int current) || current != index).Any())
        {
            FileLog.Write("icons", "Snapshot abandonné : la liste des icônes a changé pendant la lecture");
            return Array.Empty<IconLayoutItem>();
        }
        return result;
    }

    private string ReadItemName(IntPtr listView, IntPtr process, IntPtr remoteItem, IntPtr remoteText, int index)
    {
        try
        {
            var lv = new LvItemW
            {
                Mask = 0x0001,
                IItem = index,
                ISubItem = 0,
                PszText = remoteText,
                CchTextMax = 260,
            };
            int size = Marshal.SizeOf<LvItemW>();
            var buffer = new byte[size];
            IntPtr local = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(lv, local, false);
                Marshal.Copy(local, buffer, 0, size);
            }
            finally { Marshal.FreeHGlobal(local); }

            if (!WriteProcessMemory(process, remoteItem, buffer, size, out _)) return $"#{index}";
            int length = (int)SendMessage(listView, LvmGetItemTextW, (IntPtr)index, remoteItem);
            if (length <= 0 || length >= 260) return $"#{index}";
            var textBytes = new byte[260 * 2];
            int byteLength = length * 2;
            if (!ReadProcessMemory(process, remoteText, textBytes, byteLength, out IntPtr readPtr) ||
                readPtr.ToInt64() != byteLength)
                return $"#{index}";
            int read = readPtr.ToInt32();
            var decoded = System.Text.Encoding.Unicode.GetString(textBytes, 0, read);
            int zero = decoded.IndexOf('\0');
            var name = zero >= 0 ? decoded[..zero] : decoded.TrimEnd('\0');
            return string.IsNullOrEmpty(name) ? $"#{index}" : name;
        }
        catch { return $"#{index}"; }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    private static Dictionary<string, Rect>? GetMonitors()
    {
        var monitors = new Dictionary<string, Rect>(StringComparer.OrdinalIgnoreCase);
        bool valid = true;
        bool enumerated = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), Device = string.Empty };
            if (!GetMonitorInfo(monitor, ref info)) { valid = false; return false; }
            monitors[info.Device] = info.Monitor;
            return true;
        }, IntPtr.Zero);
        if (enumerated && valid && monitors.Count > 0) return monitors;
        FileLog.Write("icons", "Énumération des écrans impossible");
        return null;
    }

    public bool AreLayoutMonitorsAvailable(IEnumerable<IconLayoutItem> items)
    {
        var devices = items.Where(i => i.MonitorId.StartsWith(IconLayoutCoordinates.MonitorPrefix, StringComparison.Ordinal))
            .Select(i => i.MonitorId[IconLayoutCoordinates.MonitorPrefix.Length..]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (devices.Count == 0) return true;
        var monitors = GetMonitors();
        return monitors is not null && devices.All(monitors.ContainsKey);
    }

    public IReadOnlyList<IconLayoutItem> SnapshotAuto()
    {
        var listView = FindDesktopListView();
        var origin = new Point();
        if (listView == IntPtr.Zero || !ClientToScreen(listView, ref origin))
        {
            FileLog.Write("icons", "Capture impossible : origine du bureau indisponible");
            return Array.Empty<IconLayoutItem>();
        }
        var monitors = GetMonitors();
        if (monitors is null) return Array.Empty<IconLayoutItem>();
        var result = new List<IconLayoutItem>();
        var snapshot = Snapshot("primary", (int)GetDpiForSystem());
        if (FindDesktopListView() != listView)
        {
            FileLog.Write("icons", "Capture abandonnée : la vue du bureau a changé");
            return Array.Empty<IconLayoutItem>();
        }
        foreach (var item in snapshot)
        {
            var screenPoint = new Point { X = item.PosX + origin.X, Y = item.PosY + origin.Y };
            var handle = MonitorFromPoint(screenPoint, 0);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), Device = string.Empty };
            if (handle == IntPtr.Zero || !GetMonitorInfo(handle, ref info) || !monitors.ContainsKey(info.Device))
            {
                FileLog.Write("icons", $"Capture abandonnée : écran introuvable pour « {item.ItemName} »");
                return Array.Empty<IconLayoutItem>();
            }
            result.Add(IconLayoutCoordinates.ToMonitorRelative(item, info.Device,
                info.Monitor.Left, info.Monitor.Top, origin.X, origin.Y));
        }
        return result;
    }

    /// <summary>
    /// Restaure les positions par nom d'item, AVEC VÉRIFICATION TENANTE : après un staging
    /// de fichiers, Explorer met un délai à créer les items de la ListView ; surtout, lors
    /// d'une bascule de bureau virtuel, Explorer RECHARGE sa propre disposition mémorisée
    /// pour ce bureau APRÈS la fin de l'animation — une restauration vérifiée trop tôt est
    /// alors écrasée (validé en réel : 9/9 « restaurées » puis retour à l'ancien agencement).
    /// On boucle donc jusqu'à stabilité : relecture, (re)placement de ce qui n'est pas à la
    /// bonne coordonnée (±2 px, tolérance de la grille), et confirmation seulement après
    /// ~4 s d'application minimale ET 1,5 s sans écart. Plafond ~12 s.
    /// PLACEMENT SANS COLLISION (validé en réel) : poser un item dans une case OCCUPÉE fait
    /// décaler Explorer toutes les icônes suivantes d'une cellule — c'est le « je n'ai déplacé
    /// qu'un icône et tout a bougé » rapporté par l'utilisateur. On ne déplace donc jamais
    /// un item que vers une case VIDE : ceux dont la cible est libre d'abord, et en cas de
    /// cycle (échange de deux icônes), l'un d'eux passe par une case tampon vide intermédiaire
    /// (permutation type taquin). Sans case tampon, la restauration s'arrête.
    /// LVM_SETITEMPOSITION prend la position en valeur dans lParam (MAKELPARAM).
    /// Retourne le nombre d'items effectivement à leur position mémorisée au dernier contrôle.
    /// </summary>
    /// <param name="abort">Si fourni et passant à true (switch plus récent en cours : séquence ou profil actif changé), la boucle s'arrête immédiatement sans plus déplacer d'icônes — sinon une réapplication différée écrivait sur l'écran du profil suivant (bascule rapide, vu en réel : « 0/7 » sur le mauvais bureau).</param>
    public int Restore(IEnumerable<IconLayoutItem> items, Func<bool>? abort = null)
    {
        lock (RestoreLock)
        {
            return RestoreLocked(items, abort);
        }
    }

    public void WaitForRestoration()
    {
        lock (RestoreLock) { }
    }

    private int RestoreLocked(IEnumerable<IconLayoutItem> items, Func<bool>? abort)
    {
        var savedItems = items.ToList();
        if (savedItems.Count == 0) return 0;
        if (savedItems.GroupBy(item => item.ItemName, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
        {
            FileLog.Write("icons", "Restauration ignorée : le layout contient des noms d'icônes non uniques");
            return 0;
        }
        var listView = FindDesktopListView();
        if (listView == IntPtr.Zero) return 0;
        if (IsAutoArrangeEnabled(listView))
        {
            FileLog.Write("icons", "Restauration ignorée : 'Réorganiser automatiquement' actif");
            return 0;
        }
        var targets = ToViewCoordinates(listView, savedItems);
        if (targets is null) return 0;

        var started = DateTime.UtcNow;
        var deadline = started.AddSeconds(12);
        var minApply = started.AddSeconds(4);
        DateTime? stableSince = null;
        int matched = 0;
        bool aborted = false;
        while (true)
        {
            if (abort?.Invoke() == true) { aborted = true; break; }

            // La vue du bureau peut avoir été recréée (bascule VD) : re-découvrir le handle.
            var currentView = FindDesktopListView();
            if (currentView != IntPtr.Zero) listView = currentView;
            if (IsAutoArrangeEnabled(listView))
            {
                FileLog.Write("icons", "Restauration interrompue : 'Réorganiser automatiquement' activé");
                return 0;
            }
            var currentTargets = ToViewCoordinates(listView, savedItems);
            if (currentTargets is null) return 0;
            targets = currentTargets;

            var indexByName = SnapshotNameIndex(listView, out string? duplicateName);
            if (duplicateName is not null)
            {
                FileLog.Write("icons", $"Restauration ignorée : plusieurs icônes affichent « {duplicateName} »; leur identité est ambiguë");
                return 0;
            }
            var posByName = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
            foreach (var cur in Snapshot("primary", 96))
                if (!posByName.ContainsKey(cur.ItemName))
                    posByName[cur.ItemName] = new Point { X = cur.PosX, Y = cur.PosY };

            matched = 0;
            bool allMatched = true;
            var misplaced = new List<IconLayoutItem>();
            foreach (var item in targets)
            {
                if (!indexByName.TryGetValue(item.ItemName, out int index) ||
                    !posByName.TryGetValue(item.ItemName, out var pos))
                {
                    allMatched = false; // item pas encore apparu dans la ListView
                    continue;
                }
                if (Math.Abs(pos.X - item.PosX) <= 2 && Math.Abs(pos.Y - item.PosY) <= 2)
                {
                    // Icon is already at (or very close to) its saved position.
                    // Preserve the user's current placement - don't move it.
                    matched++;
                }
                else
                {
                    // Icon is not at its saved position - it needs restoration.
                    // But only if the user hasn't already placed it elsewhere beyond tolerance.
                    // Check if current position differs from saved by more than tolerance:
                    misplaced.Add(item);
                    allMatched = false;
                }
            }

            if (misplaced.Count > 0)
                MoveCollisionFree(listView, indexByName, posByName, misplaced, targets, abort);

            var now = DateTime.UtcNow;
            if (allMatched)
            {
                stableSince ??= now;
                // Confirmé seulement si Explorer a eu le temps d'écraser (bascule VD) et
                // que rien n'a bougé depuis 1,5 s : sinon on continue de surveiller.
                if (now >= minApply && now - stableSince.Value >= TimeSpan.FromMilliseconds(1500))
                    break;
            }
            else
            {
                stableSince = null;
            }

            if (now >= deadline) break;
            Thread.Sleep(250);
        }

        if (aborted)
            FileLog.Write("icons", $"Restauration interrompue (bascule plus récente) : {matched}/{targets.Count} à leur place au dernier contrôle");
        else if (matched < targets.Count)
            FileLog.Write("icons", $"Restauration positions incomplète : {matched}/{targets.Count} à leur place");
        return matched;
    }

    private static List<IconLayoutItem>? ToViewCoordinates(IntPtr listView, IEnumerable<IconLayoutItem> items)
    {
        var origin = new Point();
        if (!ClientToScreen(listView, ref origin))
        {
            FileLog.Write("icons", "Restauration impossible : origine du bureau indisponible");
            return null;
        }
        var monitors = GetMonitors();
        if (monitors is null) return null;
        int currentDpi = Math.Max(96, (int)GetDpiForSystem());
        var result = new List<IconLayoutItem>();
        foreach (var item in items)
        {
            if (!item.MonitorId.StartsWith(IconLayoutCoordinates.MonitorPrefix, StringComparison.Ordinal))
            {
                result.Add(IconLayoutCoordinates.ToView(item, 0, 0, 0, 0, currentDpi));
                continue;
            }
            string device = item.MonitorId[IconLayoutCoordinates.MonitorPrefix.Length..];
            if (!monitors.TryGetValue(device, out var monitor))
            {
                FileLog.Write("icons", $"Restauration suspendue : écran {device} indisponible");
                return null;
            }
            result.Add(IconLayoutCoordinates.ToView(item, monitor.Left, monitor.Top, origin.X, origin.Y, currentDpi));
        }
        return result;
    }

    private static void SetItemPosition(IntPtr listView, int index, int x, int y)
    {
        IntPtr lParam = (IntPtr)((y & 0xFFFF) << 16 | (x & 0xFFFF));
        SendMessage(listView, LvmSetItemPosition, (IntPtr)index, lParam);
    }

    private static bool AtPosition(Point pos, int x, int y) =>
        Math.Abs(pos.X - x) <= 2 && Math.Abs(pos.Y - y) <= 2;

    /// <summary>Pas de grille déduit des positions connues (plus petit écart positif), avec replis.</summary>
    private static (int Dx, int Dy) GridStep(IEnumerable<Point> points, IEnumerable<IconLayoutItem> targets)
    {
        int MinStep(IEnumerable<int> values, int fallback)
        {
            var sorted = values.Distinct().OrderBy(v => v).ToList();
            int best = int.MaxValue;
            for (int i = 1; i < sorted.Count; i++)
                if (sorted[i] - sorted[i - 1] > 2) best = Math.Min(best, sorted[i] - sorted[i - 1]);
            return best == int.MaxValue ? fallback : best;
        }
        var pts = points.ToList();
        int dx = MinStep(pts.Select(p => p.X).Concat(targets.Select(t => t.PosX)), 76);
        int dy = MinStep(pts.Select(p => p.Y).Concat(targets.Select(t => t.PosY)), 120);
        return (dx, dy);
    }

    /// <summary>
    /// Première case tampon libre SUR LA VRAIE GRILLE Explorer (ni occupée, ni cible protégée).
    /// Explorer arrondit toute position demandée à la cellule de grille la plus proche
    /// (validé en réel : (112,2) -&gt; (180,2), pas de grille 144×153 à 150 %) : proposer une
    /// case hors grille fait atterrir l'icône dans une cellule voisine potentiellement
    /// OCCUPÉE, et Explorer décale alors les suivantes en cascade — le « je bouge un icône,
    /// tout bouge » rapporté. On ne propose donc que des cellules construites à partir des
    /// colonnes/lignes réellement présentes (occupées ou cibles), prolongées d'un pas réel :
    /// grille existante, sous la dernière ligne, au-dessus de la première, à droite de la
    /// dernière colonne, à gauche de la première.
    /// </summary>
    private static (int X, int Y)? FindBufferCell(
        IntPtr listView,
        IReadOnlyDictionary<(int, int), string> occupied,
        IReadOnlyCollection<(int, int)> protectedCells,
        int dx, int dy)
    {
        var protectedSet = new HashSet<(int, int)>(protectedCells);
        bool Free((int X, int Y) c)
        {
            var point = new Point { X = c.X, Y = c.Y };
            return ClientToScreen(listView, ref point) && MonitorFromPoint(point, 0) != IntPtr.Zero &&
                !occupied.Keys.Any(p => Math.Abs(p.Item1 - c.X) <= 2 && Math.Abs(p.Item2 - c.Y) <= 2) &&
                !protectedSet.Any(p => Math.Abs(p.Item1 - c.X) <= 2 && Math.Abs(p.Item2 - c.Y) <= 2);
        }

        var xs = occupied.Keys.Select(k => k.Item1).Concat(protectedCells.Select(c => c.Item1))
            .Distinct().OrderBy(v => v).ToList();
        var ys = occupied.Keys.Select(k => k.Item2).Concat(protectedCells.Select(c => c.Item2))
            .Distinct().OrderBy(v => v).ToList();
        if (xs.Count == 0 || ys.Count == 0) return null;

        static int MinPositiveStep(List<int> sorted, int fallback)
        {
            int best = int.MaxValue;
            for (int i = 1; i < sorted.Count; i++)
                if (sorted[i] - sorted[i - 1] > 2) best = Math.Min(best, sorted[i] - sorted[i - 1]);
            return best == int.MaxValue ? fallback : best;
        }
        int stepY = MinPositiveStep(ys, dy > 2 ? dy : 153);
        // Pas horizontal déduit du vertical (144/153 à 150 %, ratio invariant d'échelle)
        // uniquement en dernier recours (colonne unique déjà couverte par les phases 1-2).
        int stepX = MinPositiveStep(xs, Math.Max(1, (int)Math.Round(stepY * 144.0 / 153.0)));

        // 1) Grille existante (colonnes × lignes connues)
        foreach (int y in ys)
            foreach (int x in xs)
                if (Free((x, y))) return (x, y);
        // 2) Sous la dernière ligne, mêmes colonnes
        foreach (int x in xs)
            if (Free((x, ys[^1] + stepY))) return (x, ys[^1] + stepY);
        // 3) Au-dessus de la première ligne
        foreach (int x in xs)
            if (Free((x, ys[0] - stepY))) return (x, ys[0] - stepY);
        // 4) À droite de la dernière colonne
        foreach (int y in ys)
            if (Free((xs[^1] + stepX, y))) return (xs[^1] + stepX, y);
        // 5) À gauche de la première colonne
        foreach (int y in ys)
            if (Free((xs[0] - stepX, y))) return (xs[0] - stepX, y);
        return null;
    }

    /// <summary>
    /// Déplace les items mal placés SANS jamais poser dans une case occupée (voir Restore) :
    /// d'abord ceux dont la cible est libre, sinon passage par une case tampon vide.
    /// L'occupation est suivie localement (les index ListView ne changent pas pendant les moves) ;
    /// Si aucune case tampon n'est disponible, la restauration s'arrête sans placement direct.
    /// </summary>
    private void MoveCollisionFree(
        IntPtr listView,
        Dictionary<string, int> indexByName,
        Dictionary<string, Point> posByName,
        List<IconLayoutItem> misplaced,
        List<IconLayoutItem> targets,
        Func<bool>? abort)
    {
        var occupied = new Dictionary<(int, int), string>();
        var localPos = new Dictionary<string, (int X, int Y)>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in posByName)
        {
            localPos[kv.Key] = (kv.Value.X, kv.Value.Y);
            if (!occupied.TryAdd((kv.Value.X, kv.Value.Y), kv.Key))
            {
                FileLog.Write("icons", "Restauration suspendue : plusieurs icônes occupent la même position");
                return;
            }
        }

        var targetCells = targets.Select(t => (t.PosX, t.PosY)).ToList();
        var (dx, dy) = GridStep(posByName.Values, targets);

        bool MoveTo(IconLayoutItem item, int x, int y)
        {
            if (abort?.Invoke() == true || x < short.MinValue || x > short.MaxValue ||
                y < short.MinValue || y > short.MaxValue ||
                !indexByName.TryGetValue(item.ItemName, out int idx)) return false;
            var currentIndex = SnapshotNameIndex(listView, out var duplicate);
            if (duplicate is not null || !currentIndex.TryGetValue(item.ItemName, out int actualIndex) || actualIndex != idx)
                return false;
            var before = Snapshot("primary", 96);
            if (before.Count != localPos.Count ||
                before.Any(i => !localPos.TryGetValue(i.ItemName, out var p) || p != (i.PosX, i.PosY)))
                return false;
            SetItemPosition(listView, idx, x, y);
            var after = Snapshot("primary", 96);
            if (after.Count != localPos.Count || after.Any(i =>
                string.Equals(i.ItemName, item.ItemName, StringComparison.OrdinalIgnoreCase)
                    ? !AtPosition(new Point { X = i.PosX, Y = i.PosY }, x, y)
                    : !localPos.TryGetValue(i.ItemName, out var p) || p != (i.PosX, i.PosY)))
            {
                FileLog.Write("icons", $"Déplacement non conforme pour « {item.ItemName} » : nouvelle lecture nécessaire");
                return false;
            }
            if (localPos.TryGetValue(item.ItemName, out var old))
                occupied.Remove(old);
            var moved = after.First(i => string.Equals(i.ItemName, item.ItemName, StringComparison.OrdinalIgnoreCase));
            localPos[item.ItemName] = (moved.PosX, moved.PosY);
            occupied[(moved.PosX, moved.PosY)] = item.ItemName;
            return true;
        }

        var remaining = new List<IconLayoutItem>(misplaced);
        int guard = remaining.Count * 3 + 3;
        while (remaining.Count > 0 && guard-- > 0)
        {
            bool movedAny = false;
            foreach (var item in remaining.ToList())
            {
                string? occupant = occupied.FirstOrDefault(entry =>
                    Math.Abs(entry.Key.Item1 - item.PosX) <= 2 &&
                    Math.Abs(entry.Key.Item2 - item.PosY) <= 2).Value;
                if (occupant is null ||
                    string.Equals(occupant, item.ItemName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!MoveTo(item, item.PosX, item.PosY)) return;
                    remaining.Remove(item);
                    movedAny = true;
                }
            }
            if (remaining.Count == 0) break;

            if (!movedAny)
            {
                var first = remaining[0];
                string? occupant = occupied.FirstOrDefault(entry =>
                    Math.Abs(entry.Key.Item1 - first.PosX) <= 2 &&
                    Math.Abs(entry.Key.Item2 - first.PosY) <= 2).Value;
                if (occupant is null || !remaining.Any(i =>
                    string.Equals(i.ItemName, occupant, StringComparison.OrdinalIgnoreCase)))
                {
                    FileLog.Write("icons", $"Position de « {first.ItemName} » occupée par une icône hors disposition");
                    return;
                }
                var buffer = FindBufferCell(listView, occupied, targetCells, dx, dy);
                if (buffer is { } buf)
                {
                    if (!MoveTo(remaining[0], buf.X, buf.Y)) return;
                }
                else
                {
                    FileLog.Write("icons", "Aucune case tampon libre : restauration interrompue pour éviter une cascade");
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Restaure la position d'UN SEUL icône (gestion individuelle, onglet Icônes), sans
    /// décaler les autres : échange avec l'occupant de la cible via une case tampon vide
    /// (déplacements uniquement vers des cases libres). Retourne true si l'icône est à sa
    /// position mémorisée au dernier contrôle.
    /// </summary>
    public bool RestoreSingle(IconLayoutItem item, Func<bool>? abort = null)
    {
        lock (RestoreLock)
        {
            return RestoreSingleLocked(item, abort);
        }
    }

    private bool RestoreSingleLocked(IconLayoutItem item, Func<bool>? abort)
    {
        var listView = FindDesktopListView();
        if (listView == IntPtr.Zero) return false;
        if (IsAutoArrangeEnabled(listView))
        {
            FileLog.Write("icons", "Restauration individuelle ignorée : 'Réorganiser automatiquement' actif");
            return false;
        }
        var targets = ToViewCoordinates(listView, new[] { item });
        if (targets is null) return false;
        item = targets[0];

        var deadline = DateTime.UtcNow.AddSeconds(4);
        bool placed = false;
        while (DateTime.UtcNow < deadline)
        {
            if (abort?.Invoke() == true) break;
            var currentView = FindDesktopListView();
            if (currentView != IntPtr.Zero) listView = currentView;
            if (IsAutoArrangeEnabled(listView))
            {
                FileLog.Write("icons", "Restauration individuelle interrompue : 'Réorganiser automatiquement' activé");
                return false;
            }
            var indexByName = SnapshotNameIndex(listView, out string? duplicateName);
            if (duplicateName is not null)
            {
                FileLog.Write("icons", $"Restauration individuelle ignorée : plusieurs icônes affichent « {duplicateName} »; leur identité est ambiguë");
                return false;
            }
            var posByName = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
            foreach (var cur in Snapshot("primary", 96))
                if (!posByName.ContainsKey(cur.ItemName))
                    posByName[cur.ItemName] = new Point { X = cur.PosX, Y = cur.PosY };

            if (!posByName.TryGetValue(item.ItemName, out var pos) ||
                !indexByName.ContainsKey(item.ItemName))
            {
                Thread.Sleep(250); // pas encore apparu dans la ListView
                continue;
            }
            if (AtPosition(pos, item.PosX, item.PosY)) { placed = true; break; }

            string? occupant = null;
            foreach (var kv in posByName)
                if (!string.Equals(kv.Key, item.ItemName, StringComparison.OrdinalIgnoreCase) &&
                    AtPosition(kv.Value, item.PosX, item.PosY)) { occupant = kv.Key; break; }

            var moves = new List<IconLayoutItem> { item };
            if (occupant is not null && indexByName.ContainsKey(occupant))
            {
                moves.Add(item with { ItemName = occupant, PosX = pos.X, PosY = pos.Y });
            }
            MoveCollisionFree(listView, indexByName, posByName, moves, moves, abort);
            Thread.Sleep(250);
        }
        if (!placed)
            FileLog.Write("icons", $"Restauration individuelle incomplète : {item.ItemName}");
        return placed;
    }

    private Dictionary<string, int> SnapshotNameIndex(IntPtr listView, out string? duplicateName)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        duplicateName = null;
        int count = (int)SendMessage(listView, LvmGetItemCount, IntPtr.Zero, IntPtr.Zero);
        if (count <= 0) return map;
        GetWindowThreadProcessId(listView, out uint pid);
        var process = OpenProcess(ProcessVmOperation | ProcessVmRead | ProcessVmWrite | ProcessQueryInformation, false, pid);
        if (process == IntPtr.Zero) return map;
        IntPtr remoteItem = VirtualAllocEx(process, IntPtr.Zero, (UIntPtr)Marshal.SizeOf<LvItemW>(), MemCommit | MemReserve, PageReadWrite);
        IntPtr remoteText = VirtualAllocEx(process, IntPtr.Zero, (UIntPtr)(260 * 2), MemCommit | MemReserve, PageReadWrite);
        try
        {
            if (remoteItem == IntPtr.Zero || remoteText == IntPtr.Zero) return map;
            for (int i = 0; i < count; i++)
            {
                string name = ReadItemName(listView, process, remoteItem, remoteText, i);
                if (name == $"#{i}")
                {
                    duplicateName = "lecture impossible";
                    return map;
                }
                if (!map.TryAdd(name, i)) duplicateName = name;
            }
        }
        finally
        {
            if (remoteItem != IntPtr.Zero) VirtualFreeEx(process, remoteItem, UIntPtr.Zero, MemRelease);
            if (remoteText != IntPtr.Zero) VirtualFreeEx(process, remoteText, UIntPtr.Zero, MemRelease);
            CloseHandle(process);
        }
        return map;
    }
}
