using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.Json;

namespace DeskSphere.Automation;

/// <summary>
/// Validation des règles d'automatisation (plan §7).
/// Principles : actions typées (pas de chaîne libre interprétée par un shell),
/// PowerShell seulement sur script approuvé par hash, webhooks https par défaut
/// avec garde SSRF (hôtes privés/loopback refusés sauf opt-in local explicite).
/// </summary>
public static class AutomationValidator
{
    public const int MaxTimeoutSeconds = 600;

    /// <param name="approvedScriptSha256">
    /// Empreintes SHA256 des scripts PowerShell approuvés par l'utilisateur (META du store).
    /// Clés = chemins absolus normalisés.
    /// </param>
    public static IReadOnlyList<string> Validate(
        AutomationRule rule,
        IReadOnlyDictionary<string, string>? approvedScriptSha256 = null,
        Func<string, string?>? sha256OfFile = null)
    {
        var errors = new List<string>();

        if (rule.TimeoutSeconds < 1 || rule.TimeoutSeconds > MaxTimeoutSeconds)
            errors.Add($"TimeoutSeconds doit être entre 1 et {MaxTimeoutSeconds}.");

        JsonDocument? doc = null;
        try { doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(rule.ParamsJson) ? "{}" : rule.ParamsJson); }
        catch (JsonException) { errors.Add("ParamsJson n'est pas un JSON valide."); return errors; }

        using (doc)
        {
            var root = doc.RootElement;
            string? GetString(string name) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            bool GetBool(string name) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

            switch (rule.ActionType)
            {
                case ActionType.StartProcess:
                    if (string.IsNullOrWhiteSpace(GetString("fileName")))
                        errors.Add("start-process : 'fileName' est requis.");
                    break;

                case ActionType.KillProcess:
                    if (string.IsNullOrWhiteSpace(GetString("processName")))
                        errors.Add("kill-process : 'processName' est requis.");
                    break;

                case ActionType.PowerShellFile:
                {
                    var path = GetString("filePath");
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        errors.Add("powershell-file : 'filePath' est requis.");
                        break;
                    }
                    var full = Path.GetFullPath(path);
                    if (!full.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
                        errors.Add("powershell-file : seul un fichier .ps1 est accepté.");
                    if (approvedScriptSha256 is null || sha256OfFile is null ||
                        !approvedScriptSha256.TryGetValue(full, out var expected) ||
                        !string.Equals(sha256OfFile(full), expected, StringComparison.OrdinalIgnoreCase))
                        errors.Add("powershell-file : script non approuvé (hash inconnu ou modifié). Approbation explicite requise.");
                    break;
                }

                case ActionType.Webhook:
                {
                    var urlText = GetString("url");
                    if (!Uri.TryCreate(urlText, UriKind.Absolute, out var uri))
                    {
                        errors.Add("webhook : 'url' doit être une URL absolue.");
                        break;
                    }
                    bool allowHttp = GetBool("allowHttp");
                    bool allowPrivate = GetBool("allowPrivateHost");
                    if (uri.Scheme != Uri.UriSchemeHttps && !(allowHttp && uri.Scheme == Uri.UriSchemeHttp))
                        errors.Add("webhook : https requis (http seulement avec allowHttp explicite).");
                    if (!allowPrivate && IsPrivateOrLoopbackHost(uri.Host))
                        errors.Add("webhook : hôte privé/loopback refusé (SSRF guard). Opt-in 'allowPrivateHost' pour un service local type Ollama.");
                    break;
                }

                case ActionType.SetWallpaper:
                    if (string.IsNullOrWhiteSpace(GetString("path")))
                        errors.Add("set-wallpaper : 'path' est requis.");
                    break;

                case ActionType.SwitchDesktop:
                    if (string.IsNullOrWhiteSpace(GetString("desktopId")) && string.IsNullOrWhiteSpace(GetString("slug")))
                        errors.Add("switch-desktop : 'desktopId' ou 'slug' est requis.");
                    break;

                case ActionType.Notify:
                    if (string.IsNullOrWhiteSpace(GetString("title")))
                        errors.Add("notify : 'title' est requis.");
                    break;
            }
        }
        return errors;
    }

    /// <summary>Garde SSRF pure (chaîne), sans résolution DNS : localhost, ::1, plages RFC1918 + link-local.</summary>
    public static bool IsPrivateOrLoopbackHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        var h = host.Trim().Trim('[', ']').ToLowerInvariant();
        if (h is "localhost" or "::1" or "0.0.0.0") return true;
        if (h.EndsWith(".local", StringComparison.Ordinal)) return true;
        if (IPAddress.TryParse(h, out var ip))
        {
            if (IPAddress.IsLoopback(ip)) return true;
            var b = ip.GetAddressBytes();
            if (b.Length == 4)
            {
                if (b[0] == 10) return true;                                    // 10.0.0.0/8
                if (b[0] == 192 && b[1] == 168) return true;                    // 192.168.0.0/16
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;       // 172.16.0.0/12
                if (b[0] == 169 && b[1] == 254) return true;                    // link-local
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;      // CGNAT 100.64/10
            }
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return true;
        }
        return false;
    }
}
