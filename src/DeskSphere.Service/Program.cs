using System.IO.Pipes;
using System.Text;
using DeskSphere.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DeskSphere.Service;

/// <summary>
/// Service Windows OPTIONNEL (plan §2.2/§3) : il tourne en Session 0 et ne touche
/// NI au bureau, NI aux profils utilisateurs. Son seul rôle MVP : recevoir les
/// heartbeats d'agents de session et relayer les ticks de planification via
/// named pipe. Toute manipulation de bureau reste dans l'agent de session.
/// </summary>
internal static class Program
{
    private static void Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddWindowsService(options => options.ServiceName = "DeskSphere.Service");
        builder.Services.AddHostedService<RelayWorker>();
        builder.Build().Run();
    }
}

internal sealed class RelayWorker : BackgroundService
{
    private const string PipeName = "DeskSphere.Service";
    private const string LogDir = @"C:\ProgramData\DeskSphere\Logs";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Log("Service démarré (Session 0) : relais pipe uniquement, aucun accès bureau/profil.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(
                    PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };

                string? line;
                while ((line = await reader.ReadLineAsync(stoppingToken).ConfigureAwait(false)) is not null)
                {
                    var msg = IpcMessage.TryDeserialize(line);
                    if (msg is null) continue;
                    if (msg.Kind == IpcKinds.Ping)
                    {
                        await writer.WriteLineAsync(IpcMessage.Serialize(new IpcMessage(IpcKinds.Pong)).AsMemory(), stoppingToken)
                            .ConfigureAwait(false);
                    }
                    else if (msg.Kind is IpcKinds.SessionHeartbeat or IpcKinds.ScheduleRegister)
                    {
                        Log($"Reçu {msg.Kind} à {msg.Timestamp:HH:mm:ss}");
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"Erreur pipe : {ex.Message}");
                await Task.Delay(2000, stoppingToken).ConfigureAwait(false);
            }
        }
        Log("Service arrêté.");
    }

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            File.AppendAllText(Path.Combine(LogDir, "service.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { /* le journal du service ne doit jamais le faire échouer */ }
    }
}
