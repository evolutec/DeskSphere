using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using DeskSphere.Core;
using Forms = System.Windows.Forms;

namespace DeskSphere.App;

/// <summary>
/// Icône de zone de notification : l'agent reste vivant en tray quand la fenêtre
/// principale est fermée (comportement d'un agent de session, pas d'un service).
/// </summary>
public sealed class TrayAgent : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Func<IReadOnlyList<DesktopProfile>> _profiles;
    private readonly Action<DesktopProfile> _switchTo;
    private readonly Action _showWindow;
    private readonly Action _exitApp;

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
        // Pas d'action « capturer les icônes » ici : la capture des positions est
        // automatique (capture continue + capture à chaque bascule, voir MainWindow).

        var menu = new Forms.ContextMenuStrip();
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
    }

    private void RebuildMenu(Forms.ContextMenuStrip menu)
    {
        menu.Items.Clear();
        menu.Items.Add("Ouvrir DeskSphere", null, (_, _) => _showWindow());

        var switchMenu = new Forms.ToolStripMenuItem("Basculer vers le profil");
        foreach (var profile in _profiles())
        {
            var captured = profile;
            switchMenu.DropDownItems.Add(captured.Name, null, (_, _) => _switchTo(captured));
        }
        if (switchMenu.DropDownItems.Count == 0)
            switchMenu.DropDownItems.Add("(aucun profil)", null, null);
        menu.Items.Add(switchMenu);

        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quitter DeskSphere", null, (_, _) => _exitApp());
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
            var uri = new Uri("pack://application:,,,/Resources/deskSphere.png");
            var streamInfo = Application.GetResourceStream(uri);
            if (streamInfo == null || streamInfo.Stream == null)
                return SystemIcons.Application;
            using var src = new System.Drawing.Bitmap(streamInfo.Stream);
            // Zone de notification : 32 px couvre 100 % et haut DPI, Windows réadapte si besoin.
            using var resized = new System.Drawing.Bitmap(src, new System.Drawing.Size(32, 32));
            var hicon = resized.GetHicon();
            return Icon.FromHandle(hicon);
        }
        catch
        {
            return SystemIcons.Application;
        }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
