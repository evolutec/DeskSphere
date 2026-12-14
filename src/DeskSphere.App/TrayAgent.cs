using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using DeskSphere.App.Localization;
using DeskSphere.Core;
using Forms = System.Windows.Forms;
using FormsNative = System.Windows.Forms.NativeWindow;

namespace DeskSphere.App;

/// <summary>
/// Icône de zone de notification : l'agent reste vivant en tray quand la fenêtre
/// principale est fermée (comportement d'un agent de session, pas d'un service).
/// </summary>
public sealed class TrayAgent : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly TaskbarCreatedListener _taskbarListener;
    private readonly Func<IReadOnlyList<DesktopProfile>> _profiles;
    private readonly Action<DesktopProfile> _switchTo;
    private readonly Action _showWindow;
    private readonly Action _exitApp;
    // Référence conservée pour empêcher le garbage collector de libérer le bitmap
    // dont dépend le HICON de l'icône de zone de notification.
    private static System.Drawing.Bitmap? _trayIconBitmap;

    public TrayAgent(
        Func<IReadOnlyList<DesktopProfile>> profiles,
        Action<DesktopProfile> switchTo,
        Action showWindow,
        Action exitApp)
    {
        _profiles = profiles;
        _switchTo = switchTo;
        _showWindow = showWindow;
        _exitApp = exitApp;

        var menu = new Forms.ContextMenuStrip
        {
            Renderer = new TrayMenuRenderer(),
            ImageScalingSize = new System.Drawing.Size(0, 0)
        };
        menu.Opening += (_, _) => RebuildMenu(menu);

        _icon = new Forms.NotifyIcon
        {
            Icon = LoadDeskSphereIcon(),
            Text = "DeskSphere",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => _showWindow();
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left && e.Clicks == 2) _showWindow();
        };

        // Si Explorer redémarre (ou après une veille/réveil qui le relance), l'icône de zone
        // de notification disparaît : Windows diffuse alors « TaskbarCreated » et on se réinscrit.
        _taskbarListener = new TaskbarCreatedListener();
        _taskbarListener.TaskbarCreated += RebuildTrayIcon;
    }

    private void RebuildMenu(Forms.ContextMenuStrip menu)
    {
        menu.Items.Clear();
        menu.Items.Add(Loc.Get("Tray_Open"), null, (_, _) => _showWindow());

        var switchMenu = new Forms.ToolStripMenuItem(Loc.Get("Tray_SwitchToProfile"));
        foreach (var profile in _profiles())
        {
            var captured = profile;
            switchMenu.DropDownItems.Add(captured.Name, null, (_, _) => _switchTo(captured));
        }
        if (switchMenu.DropDownItems.Count == 0)
            switchMenu.DropDownItems.Add(Loc.Get("Common_NoneProfile"), null, null);
        menu.Items.Add(switchMenu);

        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(Loc.Get("Tray_Quit"), null, (_, _) => _exitApp());
    }

    private void RebuildTrayIcon()
    {
        // Ré-inscription de l'icône après redémarrage d'Explorer (« TaskbarCreated ») :
        // basculer Visible force la ré-enregistrement auprès de la nouvelle barre des tâches.
        try
        {
            _icon.Visible = false;
            _icon.Visible = true;
            FileLog.Write("tray", "Icône de zone de notification ré-inscrite (TaskbarCreated)");
        }
        catch { /* bulle/icône indisponible : le journal garde la trace */ }
    }

    public void Notify(string title, string message)
    {
        try { _icon.ShowBalloonTip(3000, title, message, Forms.ToolTipIcon.Info); }
        catch { /* bulle indisponible : le journal garde la trace */ }
    }

    /// <summary>Charge l'icône DeskSphere (PNG embarqué) pour la zone de notification.</summary>
    private static Icon LoadDeskSphereIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Resources/icon.png");
            var streamInfo = Application.GetResourceStream(uri);
            if (streamInfo == null || streamInfo.Stream == null)
                return SystemIcons.Application;
            using var src = new System.Drawing.Bitmap(streamInfo.Stream);
            // Zone de notification : 48 px couvre haut DPI et rend l'icône bien visible dans le tray.
            var resized = new System.Drawing.Bitmap(src, new System.Drawing.Size(48, 48));
            var hicon = resized.GetHicon();
            // Icon.FromHandle ne copie pas le handle : le bitmap doit rester en vie pour
            // que le handle reste valide. Référence statique pour éviter la collecte (appel unique au démarrage).
            _trayIconBitmap = resized;
            return Icon.FromHandle(hicon);
        }
        catch
        {
            return SystemIcons.Application;
        }
    }

    public void Dispose()
    {
        _taskbarListener.TaskbarCreated -= RebuildTrayIcon;
        _taskbarListener.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
    }

    /// <summary>
    /// Fenêtre native cachée qui écoute le message diffusé « TaskbarCreated » par Windows
    /// quand la barre des tâches est (re)créée (démarrage, redémarrage d'Explorer, sortie de veille).
    /// </summary>
    private sealed class TaskbarCreatedListener : FormsNative, IDisposable
    {
        private static readonly uint TaskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

        public event Action? TaskbarCreated;

        public TaskbarCreatedListener() => CreateHandle(new Forms.CreateParams());

        public void Dispose()
        {
            TaskbarCreated = null;
            DestroyHandle();
            GC.SuppressFinalize(this);
        }

        protected override void WndProc(ref Forms.Message m)
        {
            if (m.Msg == TaskbarCreatedMessage)
                TaskbarCreated?.Invoke();
            base.WndProc(ref m);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessage(string lpString);
    }

    /// <summary>
    /// Renderer de menu contextuel sombre/clair adapté au thème Windows.
    /// Utilise les couleurs du système pour rester lisible quel que soit le thème.
    /// </summary>
    private sealed class TrayMenuRenderer : Forms.ToolStripProfessionalRenderer
    {
        private static readonly bool IsLightTheme;

        static TrayMenuRenderer()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                IsLightTheme = key?.GetValue("AppsUseLightTheme") is int v && v == 1;
            }
            catch
            {
                IsLightTheme = false;
            }
        }

        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(IsLightTheme ? Color.FromArgb(243, 244, 246) : Color.FromArgb(16, 18, 26));
        }

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            if (e.Item.Selected)
            {
                e.Graphics.FillRectangle(new SolidBrush(IsLightTheme
                    ? Color.FromArgb(229, 231, 235)
                    : Color.FromArgb(30, 31, 38)), e.Item.ContentRectangle);
            }
            else
            {
                base.OnRenderMenuItemBackground(e);
            }
        }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = IsLightTheme ? Color.FromArgb(17, 24, 39) : Color.FromArgb(245, 245, 245);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
        {
            e.Graphics.DrawLine(new Pen(IsLightTheme
                ? Color.FromArgb(209, 213, 219)
                : Color.FromArgb(44, 46, 54)),
                e.Item.ContentRectangle.Left, e.Item.ContentRectangle.Top + e.Item.ContentRectangle.Height / 2,
                e.Item.ContentRectangle.Right, e.Item.ContentRectangle.Top + e.Item.ContentRectangle.Height / 2);
        }

        /// <summary>
        /// Supprime la colonne d'image blanche à gauche des items du menu contextuel.
        /// </summary>
        protected override void OnRenderImageMargin(Forms.ToolStripRenderEventArgs e)
        {
            // Ne rien dessiner : pas de colonne d'image, pas de barre blanche.
        }
    }
}
