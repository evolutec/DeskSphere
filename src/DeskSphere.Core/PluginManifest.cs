using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeskSphere.Core;

/// <summary>
/// Manifeste de plugin (plan §7) : validé strictement avant tout chargement.
/// Les permissions sont déclaratives et vérifiées à l'exécution par l'hôte
/// (PS/JS hors-process ; DLL .NET seulement signées + confiance explicite).
/// </summary>
public sealed class PluginManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "0.0.0";
    /// <summary>Entrypoint relatif au dossier du plugin : .ps1, .js, .dll uniquement. Jamais de "..".</summary>
    public string EntryPoint { get; set; } = "";
    public List<string> Permissions { get; set; } = new();

    public static readonly string[] KnownPermissions =
    {
        "network", "process.list", "gpu.read", "ollama.read", "files.read", "notify",
    };

    private static readonly Regex IdPattern =
        new("^[a-z0-9][a-z0-9._-]{1,63}$", RegexOptions.CultureInvariant);

    public static bool TryParse(string json, out PluginManifest? manifest, out IReadOnlyList<string> errors)
    {
        manifest = null;
        errors = Array.Empty<string>();
        try
        {
            manifest = JsonSerializer.Deserialize<PluginManifest>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException ex)
        {
            errors = new[] { $"Manifeste JSON invalide : {ex.Message}" };
            return false;
        }
        if (manifest is null) { errors = new[] { "Manifeste vide." }; return false; }
        errors = manifest.Validate();
        return errors.Count == 0;
    }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!IdPattern.IsMatch(Id ?? ""))
            errors.Add("plugin.id : minuscules/chiffres/._- , 2 à 64 caractères.");
        if (string.IsNullOrWhiteSpace(Name))
            errors.Add("plugin.name est requis.");
        if (string.IsNullOrWhiteSpace(EntryPoint))
            errors.Add("plugin.entryPoint est requis.");
        else
        {
            var ep = EntryPoint.Replace('\\', '/');
            if (ep.StartsWith('/') || ep.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(EntryPoint))
                errors.Add("plugin.entryPoint : chemin relatif uniquement ('..' interdit).");
            if (!ep.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) &&
                !ep.EndsWith(".js", StringComparison.OrdinalIgnoreCase) &&
                !ep.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                errors.Add("plugin.entryPoint : extension .ps1, .js ou .dll requise.");
        }
        foreach (var p in Permissions ?? new List<string>())
            if (!KnownPermissions.Contains(p))
                errors.Add($"plugin.permissions : permission inconnue '{p}'.");
        return errors;
    }

    /// <summary>Résout l'entrée du plugin sous son dossier, avec garde anti path-traversal.</summary>
    public string ResolveEntryPoint(string pluginDir)
    {
        var root = Path.GetFullPath(pluginDir);
        var full = Path.GetFullPath(Path.Combine(root, EntryPoint.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Entrypoint du plugin hors de son dossier.");
        return full;
    }
}
