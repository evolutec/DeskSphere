using System;
using System.IO;
using System.Windows;
using DeskSphere.Core;
using Microsoft.Web.WebView2.Core;

namespace DeskSphere.App;

/// <summary>
/// Hôte de widget WebView2 sandboxé (plan §2.4/§7) :
/// - contenu LOCAL uniquement (fichier sous %LOCALAPPDATA%\DeskSphere\Widgets),
/// - toute navigation HTTP/HTTPS est bloquée dans NavigationStarting,
/// - pont JS limité aux messages des widgets locaux.
/// Le runtime WebView2 Evergreen est requis ; son absence est affichée, pas cachée.
/// </summary>
public partial class WidgetWindow : Window
{
    public WidgetWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            string widgetDir = Path.Combine(DeskPaths.WidgetsDir, "clock");
            Directory.CreateDirectory(widgetDir);
            string htmlPath = Path.Combine(widgetDir, "index.html");
            if (!File.Exists(htmlPath))
                File.WriteAllText(htmlPath, ClockWidgetHtml);

            await Browser.EnsureCoreWebView2Async(null);
            var core = Browser.CoreWebView2;
            core.Settings.IsWebMessageEnabled = true;
            core.Settings.IsZoomControlEnabled = false;
            core.NavigationStarting += (_, args) =>
            {
                // Seul le widget local est autorisé ; tout le reste (http/https) est refusé.
                if (!args.Uri.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                    args.Cancel = true;
            };
            core.WebMessageReceived += (_, args) =>
                FileLog.Write("widget", $"message JS: {args.WebMessageAsJson[..Math.Min(200, args.WebMessageAsJson.Length)]}");
            core.SourceChanged += (_, _) => StatusText.Visibility = Visibility.Collapsed;

            Browser.Source = new Uri(htmlPath);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"WebView2 indisponible : {ex.Message}{Environment.NewLine}Installez le runtime Evergreen Microsoft Edge WebView2.";
            FileLog.Write("widget", $"WebView2 échec : {ex.Message}");
        }
    }

    private const string ClockWidgetHtml = """
        <!doctype html>
        <html lang="fr"><head><meta charset="utf-8">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'">
        <style>body{margin:0;background:#1e1e1e;color:#eee;font-family:Segoe UI,sans-serif;display:flex;flex-direction:column;align-items:center;justify-content:center;height:100vh}
        #t{font-size:44px;font-weight:600}#d{color:#9aa;font-size:14px}</style></head>
        <body><div id="t">--:--</div><div id="d">DeskSphere</div>
        <script>
        function tick(){var n=new Date();document.getElementById('t').textContent=n.toLocaleTimeString('fr-FR',{hour:'2-digit',minute:'2-digit',second:'2-digit'});
        document.getElementById('d').textContent=n.toLocaleDateString('fr-FR',{weekday:'long',day:'numeric',month:'long'});}
        tick();setInterval(tick,1000);
        </script></body></html>
        """;
}
