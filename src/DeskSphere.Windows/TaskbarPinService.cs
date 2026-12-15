using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeskSphere.Core;

namespace DeskSphere.Windows;

/// <summary>Résultat d'une opération d'épinglage/désépinglage de la barre des tâches.</summary>
public sealed class PinResult
{
    public bool Success { get; init; }
    public string? Message { get; init; }
    public int ExitCode { get; init; }

    private PinResult() { }

    public static PinResult Ok(string? message = null) => new() { Success = true, Message = message, ExitCode = 0 };
    public static PinResult Fail(string message, int exitCode = 3) => new() { Success = false, Message = message, ExitCode = exitCode };
}

/// <summary>Contrat pour gérer les épinglages de la barre des tâches par profil.</summary>
public interface ITaskbarPinService
{
    /// <summary>Épingle un élément à la barre des tâches (chemin absolu vers .lnk/.exe/.msc/.cpl/dossier/AUMID…).</summary>
    Task<PinResult> PinAsync(string path);
    /// <summary>Désépingle les éléments correspondant au motif (nom ou joker).</summary>
    Task<PinResult> UnpinAsync(string pattern);
    /// <summary>Épingle plusieurs éléments à la barre des tâches.</summary>
    Task<PinResult> PinManyAsync(IEnumerable<string> paths);
    /// <summary>Désépingle plusieurs motifs d'éléments de la barre des tâches.</summary>
    Task<PinResult> UnpinManyAsync(IEnumerable<string> patterns);
}

/// <summary>Implémentation via Freenitial/Pin-Taskbar.ps1 (écriture directe dans le blob Taskband, pas de redémarrage Explorer).</summary>
public sealed class TaskbarPinService : ITaskbarPinService
{
    private readonly string _scriptPath;

    public TaskbarPinService()
    {
        var exeDir = AppContext.BaseDirectory;
        _scriptPath = Path.GetFullPath(Path.Combine(exeDir, "Tools", "Pin-Taskbar.ps1"));
    }

    public Task<PinResult> PinAsync(string path)
    {
        // Les .lnk stockés dans User Pinned\TaskBar sont volatils (supprimés au unpin) :
        // on épingle depuis la source stable (menu Démarrer / copie possédée DeskSphere).
        string resolved = TaskbarPinPathResolver.ResolveForPin(path);
        return RunAsync($"\"{EscapeArg(resolved)}\"");
    }

    public Task<PinResult> UnpinAsync(string pattern) => RunAsync($"-Unpin \"{EscapeArg(pattern)}\"", isUnpin: true);

    public async Task<PinResult> PinManyAsync(IEnumerable<string> paths)
    {
        var pathList = new List<string>(paths);
        if (pathList.Count == 0) return PinResult.Ok("nothing to pin");
        // Le script n'accepte qu'UN paramètre positionnel : les chemins y sont séparés
        // par ';' (« ;; » = point-virgule littéral dans un chemin). Passer plusieurs
        // arguments positionnels échouait (« PositionalParameterNotFound ») dès 2 pins.
        var joined = string.Join(";", pathList.ConvertAll(p =>
            TaskbarPinPathResolver.ResolveForPin(p).Replace(";", ";;")));
        return await RunAsync($"\"{EscapeArg(joined)}\"").ConfigureAwait(false);
    }

    public async Task<PinResult> UnpinManyAsync(IEnumerable<string> patterns)
    {
        var patternList = new List<string>(patterns);
        if (patternList.Count == 0) return PinResult.Ok("nothing to unpin");
        PinResult? lastFailure = null;
        foreach (var pattern in patternList)
        {
            var result = await RunAsync($"-Unpin \"{EscapeArg(pattern)}\"", isUnpin: true).ConfigureAwait(false);
            if (!result.Success) lastFailure = result;
        }
        return lastFailure is null ? PinResult.Ok() : PinResult.Fail(lastFailure.Message ?? "", lastFailure.ExitCode);
    }

    private async Task<PinResult> RunAsync(string arguments, bool isUnpin = false)
    {
        if (!File.Exists(_scriptPath))
            return PinResult.Fail($"Script Pin-Taskbar introuvable : {_scriptPath}");

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-ExecutionPolicy Bypass -NoProfile -File \"{_scriptPath}\" {arguments}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = Process.Start(psi);
        if (process == null)
            return PinResult.Fail("Impossible de démarrer PowerShell.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        // ConfigureAwait(false) PARTOUT dans ce service : il ne doit jamais dépendre du
        // contexte de l'appelant. Sans cela, un appelant synchrone via GetAwaiter().GetResult()
        // (ancien chemin de l'orchestrateur de bascule, sur le thread UI) deadloquait :
        // la continuation tentait de reprendre sur le thread UI bloqué. Timeout 120 s pour
        // qu'une file d'opérations ne puisse jamais rester coincée indéfiniment.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* déjà terminé */ }
            return PinResult.Fail($"Pin-Taskbar a dépassé le délai de 120 s (args={arguments})");
        }
        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        FileLog.Write("taskbar.pin", $"powershell exit={process.ExitCode} args={arguments} out={stdout.Trim()} err={stderr.Trim()}");

        if (process.ExitCode == 0) return PinResult.Ok(stdout.Trim());
        string summary = SummarizeScriptOutput(stdout, stderr);
        // Exit 2 du script = « rien à faire » : pour un unpin, l'élément est déjà absent
        // de la barre des tâches, ce qui est exactement l'état voulu.
        if (isUnpin && process.ExitCode == 2) return PinResult.Ok(summary);
        return PinResult.Fail(summary, process.ExitCode);
    }

    /// <summary>
    /// Extrait UNE ligne parlante de la sortie Pin-Taskbar (« [!] Not found : … »,
    /// « No items could be resolved -- aborting »…) pour l'affichage dans le statut.
    /// La sortie complète reste dans le journal (FileLog ci-dessus) : avant ce résumé,
    /// tout le journal du script était déversé dans le TextBlock de statut.
    /// </summary>
    internal static string SummarizeScriptOutput(string stdout, string stderr)
    {
        string source = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
        string[] lines = source.Replace("\r\n", "\n").Split('\n');
        string[] markers = { "Not found", "No items could be resolved", "No items found", "ERROR", "[X]", "FAIL" };
        foreach (string marker in markers)
        {
            foreach (string raw in lines)
            {
                if (raw.IndexOf(marker, StringComparison.OrdinalIgnoreCase) < 0) continue;
                return TruncateLine(StripTimestamp(raw.Trim()));
            }
        }
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            return TruncateLine(StripTimestamp(line));
        }
        return "Pin-Taskbar";
    }

    private static string StripTimestamp(string line)
    {
        // Retire l'horodatage « [08:27:37.554] » en tête de ligne.
        if (line.Length == 0 || line[0] != '[') return line;
        int close = line.IndexOf(']');
        return close >= 0 && close + 1 < line.Length && line[close + 1] == ' '
            ? line[(close + 2)..].Trim()
            : line;
    }

    private static string TruncateLine(string line) => line.Length > 240 ? line[..240] : line;

    private static string EscapeArg(string arg) => arg.Replace("\"", "\"\"");
}
