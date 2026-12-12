namespace DeskSphere.Core;

/// <summary>
/// Journal local minimal (plan §2.6) : un fichier par jour sous Logs\, rétention 7 jours.
/// Volontairement sans dépendance externe ; jamais de secrets ni d'arguments de processus bruts.
/// </summary>
public static class FileLog
{
    private static readonly object Gate = new();

    public static void Write(string kind, string message)
    {
        try
        {
            DeskPaths.EnsureCreated();
            PruneOldLogs();
            var file = Path.Combine(DeskPaths.LogsDir, $"desksphere-{DateTime.Now:yyyyMMdd}.log");
            var line = $"{DateTime.Now:HH:mm:ss.fff} [{kind}] {message}{Environment.NewLine}";
            lock (Gate) File.AppendAllText(file, line);
        }
        catch
        {
            // Le journal ne doit jamais faire échouer l'action journalisée.
        }
    }

    private static void PruneOldLogs()
    {
        // Appelé à chaque écriture : coûteux seulement en listing d'un petit dossier.
        var cutoff = DateTime.Now.AddDays(-7);
        foreach (var f in Directory.EnumerateFiles(DeskPaths.LogsDir, "desksphere-*.log"))
        {
            try { if (File.GetLastWriteTime(f) < cutoff) File.Delete(f); }
            catch { /* fichier verrouillé : on passe */ }
        }
    }
}
