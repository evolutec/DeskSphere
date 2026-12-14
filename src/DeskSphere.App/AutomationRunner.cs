using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeskSphere.Automation;
using DeskSphere.Core;
using DeskSphere.Windows;

namespace DeskSphere.App;

/// <summary>
/// Exécuteur d'automations typées (plan §7).
/// - Chaque règle est REVALIDÉE juste avant exécution (un profil édité à la main ne contourne rien).
/// - PowerShell : script approuvé par hash SHA256 uniquement, ExecutionPolicy AllSigned quand possible.
/// - Webhook : timeout court, garde SSRF du validateur, pas de secrets en clair dans les logs.
/// - Toute action a un timeout dur ; les processus enfants sont tués au timeout.
/// </summary>
public sealed class AutomationRunner
{
    private readonly DeskStore _store;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private bool _switching; // garde anti-récursion switch -> automation switch -> switch...

    public SwitchOrchestrator? Orchestrator { get; set; }
    public event Action<string, string>? Notified;

    public AutomationRunner(DeskStore store) => _store = store;

    public const string ApprovedScriptMetaPrefix = "approved-script:";

    /// <summary>Calcule l'empreinte d'un script et la stocke comme approuvée par l'utilisateur.</summary>
    public string ApproveScript(string path)
    {
        string full = Path.GetFullPath(path);
        string hash = Sha256Hex(full);
        _store.SetMeta(ApprovedScriptMetaPrefix + full, hash);
        _store.Audit("powershell.approved", JsonSerializer.Serialize(new { path = full, sha256 = hash }));
        return hash;
    }

    public static string Sha256Hex(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    private IReadOnlyDictionary<string, string>? ApprovedScripts()
    {
        var meta = _store.ListMetaByPrefix(ApprovedScriptMetaPrefix);
        if (meta.Count == 0) return null;
        var dict = new Dictionary<string, string>();
        foreach (var kv in meta)
            dict[kv.Key.Substring(ApprovedScriptMetaPrefix.Length)] = kv.Value;
        return dict;
    }

    public void RunDesktopSwitchRules(DesktopProfile profile)
    {
        foreach (var rule in _store.ListAutomations(profile.Id))
        {
            if (!rule.Enabled || rule.TriggerType != TriggerType.DesktopSwitch) continue;
            RunRule(rule, profile);
        }
    }

    public void RunRule(AutomationRule rule, DesktopProfile? contextProfile = null)
    {
        var errors = AutomationValidator.Validate(rule, ApprovedScripts(), p =>
        {
            try { return Sha256Hex(p); } catch { return null; }
        });
        if (errors.Count > 0)
        {
            FileLog.Write("automation", $"Règle #{rule.Id} refusée : {string.Join(" ", errors)}");
            _store.Audit("automation.rejected", JsonSerializer.Serialize(new { rule.Id, errors }));
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(rule.ParamsJson);
            var root = doc.RootElement;
            string? S(string n) => root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            switch (rule.ActionType)
            {
                case ActionType.StartProcess:
                    Process.Start(new ProcessStartInfo(S("fileName")!, S("arguments") ?? "")
                    {
                        UseShellExecute = true,
                    });
                    FileLog.Write("automation", $"start-process {S("fileName")}");
                    break;

                case ActionType.KillProcess:
                {
                    string name = (S("processName") ?? "").Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try { p.Kill(entireProcessTree: true); }
                        catch { /* déjà terminé / accès refusé : on continue */ }
                    }
                    FileLog.Write("automation", $"kill-process {name}");
                    break;
                }

                case ActionType.PowerShellFile:
                    RunPowerShell(S("filePath")!, rule.TimeoutSeconds);
                    break;

                case ActionType.Webhook:
                    RunWebhook(S("url")!, S("bodyJson")).GetAwaiter().GetResult();
                    break;

                case ActionType.SetWallpaper:
                    WallpaperService.SetForAllMonitors(S("path")!);
                    break;

                case ActionType.SwitchDesktop:
                    if (_switching) { FileLog.Write("automation", "switch-desktop ignoré (récursion)"); break; }
                    var target = _store.GetProfile(S("desktopId") ?? S("slug") ?? "");
                    if (target is not null && Orchestrator is not null)
                    {
                        _switching = true;
                        try { Orchestrator.SwitchTo(target); }
                        finally { _switching = false; }
                    }
                    break;

                case ActionType.Notify:
                    Notified?.Invoke(S("title") ?? "DeskSphere", S("message") ?? "");
                    break;
            }
            _store.Audit("automation.ok", JsonSerializer.Serialize(new { rule.Id, action = rule.ActionType.ToString() }));
        }
        catch (Exception ex)
        {
            FileLog.Write("automation", $"Règle #{rule.Id} en échec : {ex.Message}");
            _store.Audit("automation.error", JsonSerializer.Serialize(new { rule.Id, error = ex.Message }));
        }
    }

    private void RunPowerShell(string filePath, int timeoutSeconds)
    {
        var psi = new ProcessStartInfo("powershell.exe",
            $"-NoProfile -NonInteractive -ExecutionPolicy AllSigned -File \"{filePath}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("powershell.exe non démarré");
        // Lecture asynchrone pour ne pas bloquer sur un buffer plein.
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(timeoutSeconds * 1000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* déjà terminé */ }
            FileLog.Write("automation", $"powershell timeout ({timeoutSeconds}s) tué : {Path.GetFileName(filePath)}");
            return;
        }
        string output = (outTask.GetAwaiter().GetResult() + errTask.GetAwaiter().GetResult()).Trim();
        if (output.Length > 4000) output = output[..4000] + "…";
        FileLog.Write("automation", $"powershell {Path.GetFileName(filePath)} exit={proc.ExitCode} : {output}");
    }

    private async Task RunWebhook(string url, string? bodyJson)
    {
        // La validation (https + SSRF guard) a déjà eu lieu dans RunRule.
        using var content = string.IsNullOrWhiteSpace(bodyJson)
            ? null
            : new StringContent(bodyJson, Encoding.UTF8, "application/json");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = content is null
            ? await _http.GetAsync(url, cts.Token).ConfigureAwait(false)
            : await _http.PostAsync(url, content, cts.Token).ConfigureAwait(false);
        FileLog.Write("automation", $"webhook -> {(int)response.StatusCode} {new Uri(url).Host}");
    }
}
