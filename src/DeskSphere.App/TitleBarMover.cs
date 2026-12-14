using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DeskSphere.App.Localization;
using DeskSphere.Core;
using DeskSphere.Windows;

namespace DeskSphere.App;

/// <summary>
/// Bouton « envoyer vers un autre bureau virtuel » dans la barre de titre des fenêtres
/// de TOUTES les applications.
/// Windows ne permet pas d'insérer un bouton natif dans la caption d'un processus tiers
/// sans injection de code : ce service pose donc une petite fenêtre compagnon
/// topmost + WS_EX_NOACTIVATE (elle ne vole JAMAIS le focus clavier de l'application cible),
/// alignée juste à gauche des boutons Minimiser/Agrandir/Fermer de la fenêtre au premier plan,
/// et suit ses déplacements (polling 120 ms des coordonnées DWM du cadre étendu).
/// Clic → menu des bureaux virtuels (API interne) → VirtualDesktopService.TryMoveWindowToDesktop
/// (API publique IVirtualDesktopManager, déjà utilisée pour la fenêtre DeskSphere elle-même).
/// La fenêtre cible est capturée au clic sur le bouton : le menu ne dépend pas du premier plan.
/// </summary>
public sealed class TitleBarMoverService : IDisposable
{
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const int GaRoot = 2;

    private const long WsCaption = 0x00C00000;
    private const long WsMinimizeBox = 0x00020000;
    private const long WsMaximizeBox = 0x00010000;
    private const long WsExToolWindow = 0x00000080;
    private const long WsExNoActivate = 0x08000000;

    private const int DwmwaExtendedFrameBounds = 9;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpHideWindow = 0x0080;

    private static readonly IntPtr HwndTopmost = new(-1);

    private static readonly SolidColorBrush HoverBrush = Frozen(new SolidColorBrush(Color.FromArgb(46, 128, 128, 128)));
    // Fenêtre AllowsTransparency (layered) : le hit-test Windows se fait sur l'alpha — un fond
    // totalement transparent rend le bouton cliquable uniquement sur les pixels du glyphe.
    // Alpha minimal (4/255) : invisible à l'œil, mais toute la surface reçoit les clics.
    private static readonly SolidColorBrush ClickableBrush = Frozen(new SolidColorBrush(Color.FromArgb(4, 0, 0, 0)));

    private static SolidColorBrush Frozen(SolidColorBrush brush) { brush.Freeze(); return brush; }

    private readonly VirtualDesktopService _virtualDesktops;
    private readonly Func<IReadOnlyList<DesktopProfile>> _profilesProvider;
    private readonly Action<string, string> _notify;
    private readonly Window _window;
    private readonly Border _buttonSurface;
    private readonly TextBlock _glyph;
    private readonly DispatcherTimer _timer;

    private IntPtr _overlayHwnd;
    private IntPtr _targetHwnd;
    private bool _menuOpen;
    private bool _disposed;
    private bool _nativeVisible;
    private bool _hasPlacement;
    private (int X, int Y, int W, int H) _lastPlacement;
    private DateTime _lastErrorLogAt = DateTime.MinValue;

    public TitleBarMoverService(
        VirtualDesktopService virtualDesktops,
        Func<IReadOnlyList<DesktopProfile>> profilesProvider,
        Action<string, string> notify,
        string? accentHex = null)
    {
        _virtualDesktops = virtualDesktops;
        _profilesProvider = profilesProvider;
        _notify = notify;

        _glyph = new TextBlock
        {
            Text = "\u29C9", // ⧉ deux fenêtres superposées
            FontFamily = new FontFamily("Segoe UI Symbol, Segoe UI"),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        SetAccent(accentHex ?? "#6366F1");

        _buttonSurface = new Border
        {
            Background = ClickableBrush,
            Child = _glyph,
            ToolTip = Loc.Get("TitleBar_Tooltip"),
            Cursor = Cursors.Hand,
        };
        AutomationProperties.SetName(_buttonSurface, Loc.Get("TitleBar_AutomationName"));
        _buttonSurface.MouseEnter += (_, _) => _buttonSurface.Background = HoverBrush;
        _buttonSurface.MouseLeave += (_, _) => _buttonSurface.Background = ClickableBrush;
        _buttonSurface.MouseLeftButtonUp += OnButtonActivated;
        _buttonSurface.MouseRightButtonUp += OnButtonActivated;

        _window = new Window
        {
            Title = Loc.Get("TitleBar_WindowTitle"),
            Width = 64,
            Height = 40,
            Left = -10000,
            Top = -10000,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Content = _buttonSurface,
        };
        _window.SourceInitialized += OnSourceInitialized;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _timer.Tick += OnTimerTick;

        _window.Show();
        HideNative();
        _timer.Start();
        FileLog.Write("vd", "Bouton barre de titre : service démarré");
    }

    /// <summary>Met à jour la couleur du glyphe (accent DeskSphere courant).</summary>
    public void SetAccent(string? hex)
    {
        try
        {
            if (ColorConverter.ConvertFromString(hex ?? "#6366F1") is Color color)
            {
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                _glyph.Foreground = brush;
            }
        }
        catch { /* accent illisible : le glyphe garde sa couleur précédente */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        try { _window.Close(); } catch { /* déjà fermée */ }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _overlayHwnd = new WindowInteropHelper(_window).Handle;
        if (_overlayHwnd == IntPtr.Zero) return;
        // WS_EX_NOACTIVATE : les clics arrivent mais la fenêtre ne reçoit jamais l'activation
        // (le focus clavier reste dans l'application cible). WS_EX_TOOLWINDOW : pas d'entrée
        // dans la barre des tâches / Alt-Tab.
        long ex = GetWindowLongW(_overlayHwnd, GwlExStyle).ToInt64();
        SetWindowLongW(_overlayHwnd, GwlExStyle, new IntPtr(ex | WsExNoActivate | WsExToolWindow));
    }

    private void OnTimerTick(object? sender, EventArgs e) => RefreshPlacement();

    private void RefreshPlacement()
    {
        if (_disposed || _menuOpen) return;
        try
        {
            IntPtr foreground = GetForegroundWindow();
            IntPtr target = foreground == IntPtr.Zero ? IntPtr.Zero : GetAncestor(foreground, GaRoot);
            if (target == _overlayHwnd) target = _targetHwnd;

            if (!IsEligible(target))
            {
                _targetHwnd = IntPtr.Zero;
                HideNative();
                return;
            }
            _targetHwnd = target;

            if (!TryGetFrameBounds(target, out RECT frame))
            {
                HideNative();
                return;
            }

            uint dpi = GetDpiForWindow(target);
            if (dpi == 0) dpi = 96;
            double scale = dpi / 96.0;
            int buttonW = (int)Math.Round(46 * scale); // largeur d'un bouton de caption Win11 (DIP)
            int buttonH = (int)Math.Round(32 * scale); // hauteur de caption Win11 (DIP)
            int frameW = frame.Right - frame.Left;
            if (buttonW <= 0 || frameW < buttonW * 2)
            {
                HideNative();
                return;
            }

            int x = frame.Right - CaptionButtonCount(target) * buttonW - buttonW;
            int y = frame.Top;
            var placement = (x, y, buttonW, buttonH);
            if (_nativeVisible && _hasPlacement && placement == _lastPlacement) return;
            _lastPlacement = placement;
            _hasPlacement = true;

            SetWindowPos(_overlayHwnd, HwndTopmost, x, y, buttonW, buttonH, SwpNoActivate | SwpShowWindow);
            _nativeVisible = true;
        }
        catch (Exception ex)
        {
            var now = DateTime.UtcNow;
            if (now - _lastErrorLogAt > TimeSpan.FromSeconds(30))
            {
                _lastErrorLogAt = now;
                FileLog.Write("vd", $"Bouton barre de titre : placement échoué : {ex.Message}");
            }
        }
    }

    private void HideNative()
    {
        _hasPlacement = false;
        if (_overlayHwnd == IntPtr.Zero || !_nativeVisible) return;
        SetWindowPos(_overlayHwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpHideWindow);
        _nativeVisible = false;
    }

    private bool IsEligible(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || hwnd == _overlayHwnd) return false;
        if (!IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return false;

        string className = GetClassNameText(hwnd);
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "ShellExperienceHost" or "ApplicationFrameHost" or "TaskSwitcherWnd")
            return false;

        long style = GetWindowLongW(hwnd, GwlStyle).ToInt64();
        long exStyle = GetWindowLongW(hwnd, GwlExStyle).ToInt64();

        if ((style & WsCaption) != WsCaption) return false;          // pas de barre de titre
        if ((exStyle & WsExToolWindow) != 0) return false;          // fenêtres-outils : pas de boutons système
        if ((style & (WsMinimizeBox | WsMaximizeBox)) == 0) return false; // dialogues fixes : rien à déplacer proprement

        // Plein écran « réel » excluant les fenêtres maximisées (IsZoomed) : le cadre épouse
        // exactement le moniteur alors qu'aucune caption n'est utilisable.
        if (!IsZoomed(hwnd) && TryGetFrameBounds(hwnd, out RECT frame) && IsMonitorSized(hwnd, frame))
            return false;

        return true;
    }

    private static int CaptionButtonCount(IntPtr hwnd)
    {
        long style = GetWindowLongW(hwnd, GwlStyle).ToInt64();
        int count = 1; // Fermer
        if ((style & WsMinimizeBox) != 0) count++;
        if ((style & WsMaximizeBox) != 0) count++;
        return count;
    }

    private static bool IsMonitorSized(IntPtr hwnd, RECT frame)
    {
        IntPtr monitor = MonitorFromWindow(hwnd, 2); // MONITOR_DEFAULTTONEAREST
        if (monitor == IntPtr.Zero) return false;
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(monitor, ref info)) return false;
        RECT m = info.rcMonitor;
        return frame.Left == m.Left && frame.Top == m.Top && frame.Right == m.Right && frame.Bottom == m.Bottom;
    }

    private static bool TryGetFrameBounds(IntPtr hwnd, out RECT frame)
    {
        // DWMWA_EXTENDED_FRAME_BOUNDS : cadre VISUEL (sans les bordures invisibles de redimensionnement,
        // notables sur les fenêtres maximisées dont GetWindowRect dépasse l'écran).
        if (DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, out frame, Marshal.SizeOf<RECT>()) == 0
            && frame.Right - frame.Left > 10 && frame.Bottom - frame.Top > 0)
            return true;
        return GetWindowRect(hwnd, out frame) && frame.Right - frame.Left > 10;
    }

    private void OnButtonActivated(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenMenu();
    }

    private void OpenMenu()
    {
        IntPtr target = _targetHwnd;
        if (target == IntPtr.Zero || !IsWindow(target)) return;

        var menu = new ContextMenu
        {
            PlacementTarget = _buttonSurface,
            Placement = PlacementMode.Bottom,
        };
        menu.Items.Add(new MenuItem { Header = Loc.Get("TitleBar_MenuHeading"), IsEnabled = false });
        menu.Items.Add(new Separator());

        var desktopIds = _virtualDesktops.EnumerateDesktopIds();
        _virtualDesktops.TryGetCurrentDesktopId(out Guid currentDesktopId);
        var profiles = _profilesProvider();

        if (desktopIds.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = Loc.Get("TitleBar_VdUnavailable"), IsEnabled = false });
        }
        else
        {
            for (int i = 0; i < desktopIds.Count; i++)
            {
                Guid desktopId = desktopIds[i];
                string label = Loc.Format("TitleBar_DesktopFormat", i + 1);
                var linked = profiles.FirstOrDefault(p => p.VirtualDesktopGuid == desktopId);
                if (linked is not null) label += $" — {linked.Name}";
                else if (_virtualDesktops.TryGetDesktopName(desktopId, out string? winName) && !string.IsNullOrWhiteSpace(winName))
                    label += $" — {winName}";

                bool isCurrent = desktopId == currentDesktopId;
                var item = new MenuItem
                {
                    Header = label + (isCurrent ? Loc.Get("TitleBar_CurrentFormat") : ""),
                    IsEnabled = !isCurrent,
                };
                string capturedLabel = label;
                item.Click += (_, _) =>
                {
                    bool ok = _virtualDesktops.TryMoveWindowToDesktop(target, desktopId);
                    FileLog.Write("vd", $"Bouton barre de titre : fenêtre 0x{target.ToInt64():X} -> {desktopId} ({capturedLabel}) : {(ok ? "OK" : "ÉCHEC")}");
                    _notify(Loc.Get("App_Name"), ok
                        ? $"Fenêtre déplacée vers « {capturedLabel} »."
                        : $"Impossible de déplacer la fenêtre vers « {capturedLabel} ».");
                    _targetHwnd = IntPtr.Zero;
                    HideNative();
                };
                menu.Items.Add(item);
            }
        }

        menu.Closed += (_, _) =>
        {
            _menuOpen = false;
            _hasPlacement = false; // repositionnement forcé au prochain tick
        };

        _menuOpen = true;
        menu.IsOpen = true;
    }

    private static string GetClassNameText(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        int length = GetClassNameW(hwnd, sb, sb.Capacity);
        return length > 0 ? sb.ToString(0, length) : "";
    }

    // ---------- P/Invoke ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern IntPtr GetWindowLongW(IntPtr hwnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern IntPtr SetWindowLongW(IntPtr hwnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hwnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr hwndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
}
