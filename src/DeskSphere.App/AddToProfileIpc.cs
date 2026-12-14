using System;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Threading;
using DeskSphere.Core;

namespace DeskSphere.App;

/// <summary>Requête « Ajouter au profil » : profil ciblé (Id, ou slug accepté) + élément source (chemin absolu).</summary>
public sealed record AddToProfileRequest(string ProfileKey, string SourcePath);

/// <summary>
/// Parsing de l'argument --add-to-profile produit par les raccourcis « Envoyer vers »
/// (shell:sendto\DeskSphere - Ajouter au profil N.lnk) :
///   DeskSphere.App.exe --add-to-profile "&lt;ProfileId&gt;" "%1"
/// La forme --add-to-profile=&lt;id&gt; est acceptée aussi.
/// </summary>
public static class AddToProfileArgs
{
    public const string Switch = "--add-to-profile";

    public static bool TryParse(string[] args, out AddToProfileRequest? request)
    {
        request = null;
        if (args is null) return false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string? profileKey = null;
            int pathIndex = -1;

            if (string.Equals(arg, Switch, StringComparison.OrdinalIgnoreCase))
            {
                if (i + 2 < args.Length) { profileKey = args[i + 1]; pathIndex = i + 2; }
            }
            else if (arg.StartsWith(Switch + "=", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length) { profileKey = arg.Substring(Switch.Length + 1); pathIndex = i + 1; }
            }

            if (!string.IsNullOrWhiteSpace(profileKey) && pathIndex >= 0)
            {
                request = new AddToProfileRequest(profileKey.Trim().Trim('"'), args[pathIndex].Trim().Trim('"'));
                return true;
            }
        }
        return false;
    }
}

/// <summary>
/// Canal d'instance unique pour les lancements --add-to-profile de la seconde instance :
/// l'agent déjà en cours d'exécution écoute ce pipe et exécute la demande sur son thread UI,
/// puis répond OK/ERR (une ligne, tabulation comme séparateur). Le client réessaie quelques
/// secondes (l'instance principale peut encore être en train de démarrer son écoute).
/// </summary>
public static class AddToProfilePipe
{
    public static string PipeName { get; } = BuildPipeName();

    private static string BuildPipeName()
    {
        string sid;
        try { sid = WindowsIdentity.GetCurrent().User?.Value ?? "unknown"; }
        catch { sid = "unknown"; }
        var sb = new StringBuilder();
        foreach (char c in sid) sb.Append(char.IsLetterOrDigit(c) || c == '-' ? c : '-');
        return $"DeskSphere.AddToProfile.{sb}";
    }

    internal static string OneLine(string text) => text.Replace('\r', ' ').Replace('\n', ' ').Trim();

    /// <summary>Tente d'envoyer la requête à l'instance en cours. Retourne true si la réponse du serveur est OK.</summary>
    public static bool TrySend(AddToProfileRequest request, out string? message, out string? error)
    {
        message = null;
        error = null;
        var deadline = DateTime.UtcNow.AddSeconds(8);
        Exception? last = null;

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
                client.Connect(700);
                using (var writer = new StreamWriter(client, Encoding.UTF8))
                {
                    writer.WriteLine($"{OneLine(request.ProfileKey)}\t{OneLine(request.SourcePath)}");
                    writer.Flush();

                    using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                    string? response = reader.ReadLine();
                    if (response is null)
                    {
                        error = "DeskSphere en cours d'exécution a fermé la connexion sans réponse.";
                        return false;
                    }
                    var parts = response.Split('\t', 2);
                    string payload = parts.Length > 1 ? parts[1] : "";
                    if (parts[0] == "OK") { message = payload; return true; }
                    error = string.IsNullOrWhiteSpace(payload) ? "Échec de l'ajout au profil." : payload;
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
            {
                last = ex;
                Thread.Sleep(350);
            }
        }

        error = $"DeskSphere en cours d'exécution n'a pas répondu{(last is null ? "" : $" ({last.Message})")}.";
        return false;
    }
}

/// <summary>
/// Serveur pipe de l'instance principale : chaque connexion = une demande --add-to-profile,
/// exécutée via le handler fourni (qui marshal sur le thread UI de MainWindow).
/// </summary>
public sealed class AddToProfilePipeServer : IDisposable
{
    private readonly Func<AddToProfileRequest, (bool Ok, string Message)> _handler;
    private volatile bool _stopped;
    private NamedPipeServerStream? _current;

    public AddToProfilePipeServer(Func<AddToProfileRequest, (bool Ok, string Message)> handler)
    {
        _handler = handler;
        var thread = new Thread(Loop) { IsBackground = true, Name = "DeskSphere.AddToProfilePipe" };
        thread.Start();
    }

    private void Loop()
    {
        while (!_stopped)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(AddToProfilePipe.PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte);
                _current = server;
                server.WaitForConnection();

                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                using var writer = new StreamWriter(server, Encoding.UTF8);

                string? line = reader.ReadLine();
                if (line is not null)
                {
                    var parts = line.Split('\t', 2);
                    if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
                    {
                        writer.WriteLine("ERR\tRequête invalide.");
                    }
                    else
                    {
                        var (ok, message) = _handler(new AddToProfileRequest(parts[0], parts[1]));
                        writer.WriteLine($"{(ok ? "OK" : "ERR")}\t{AddToProfilePipe.OneLine(message)}");
                    }
                    writer.Flush();
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                if (!_stopped) FileLog.Write("sendto", $"Pipe AddToProfile : {ex.Message}");
            }
            catch (Exception ex)
            {
                if (!_stopped) FileLog.Write("sendto", $"Pipe AddToProfile : {ex.GetType().Name} {ex.Message}");
            }
            finally
            {
                _current = null;
                try { server?.Dispose(); } catch { /* déjà fermé */ }
            }
        }
    }

    public void Dispose()
    {
        _stopped = true;
        try { _current?.Dispose(); } catch { /* déjà fermé */ }
    }
}
