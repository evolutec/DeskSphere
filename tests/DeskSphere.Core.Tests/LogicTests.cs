using DeskSphere.Automation;
using DeskSphere.Core;
using Xunit;

namespace DeskSphere.Core.Tests;

public class LogicTests
{
    [Theory]
    [InlineData("Développement IA", "developpement-ia")]
    [InlineData("  PRO  ", "pro")]
    [InlineData("Perso & Loisirs!", "perso-loisirs")]
    [InlineData("", "bureau")]
    [InlineData(null, "bureau")]
    [InlineData("Bureau   42", "bureau-42")]
    public void Slugify_Normalizes(string? input, string expected)
    {
        Assert.Equal(expected, DeskPaths.Slugify(input));
    }

    [Fact]
    public void RenameSlugFolders_MovesDesktopAndStash()
    {
        string root = Path.Combine(Path.GetTempPath(), "desksphere-rename-" + Guid.NewGuid().ToString("N"));
        try
        {
            string desk = Path.Combine(root, "Desktops", "ancien");
            string stash = Path.Combine(root, "HiddenIcons", "ancien");
            Directory.CreateDirectory(desk);
            Directory.CreateDirectory(stash);
            File.WriteAllText(Path.Combine(desk, "a.lnk"), "x");
            File.WriteAllText(Path.Combine(stash, "b.lnk"), "y");

            DeskPaths.RenameSlugFolders(root, "ancien", "nouveau");
            Assert.True(File.Exists(Path.Combine(root, "Desktops", "nouveau", "a.lnk")));
            Assert.True(File.Exists(Path.Combine(root, "HiddenIcons", "nouveau", "b.lnk")));
            Assert.False(Directory.Exists(desk));

            // Absent = no-op silencieux ; même slug = no-op.
            DeskPaths.RenameSlugFolders(root, "inexistant", "autre");
            DeskPaths.RenameSlugFolders(root, "nouveau", "nouveau");
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public void RenameSlugFolders_DestinationExists_NoPartialMove()
    {
        string root = Path.Combine(Path.GetTempPath(), "desksphere-rename-" + Guid.NewGuid().ToString("N"));
        try
        {
            string desk = Path.Combine(root, "Desktops", "ancien");
            string stash = Path.Combine(root, "HiddenIcons", "ancien");
            Directory.CreateDirectory(desk);
            Directory.CreateDirectory(stash);
            Directory.CreateDirectory(Path.Combine(root, "HiddenIcons", "nouveau")); // collision sur le 2e dossier

            Assert.Throws<InvalidOperationException>(() => DeskPaths.RenameSlugFolders(root, "ancien", "nouveau"));
            // Aucun déplacement partiel : les sources sont intactes, rien n'a été créé côté Desktops.
            Assert.True(Directory.Exists(desk));
            Assert.True(Directory.Exists(stash));
            Assert.False(Directory.Exists(Path.Combine(root, "Desktops", "nouveau")));
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public void NextOccurrence_TodayIfFutureElseTomorrow()
    {
        var t = new TimeOnly(8, 0);
        Assert.Equal(new DateTime(2026, 12, 10, 8, 0, 0),
            ScheduleCalculator.NextOccurrence(t, new DateTime(2026, 12, 10, 7, 59, 0)));
        Assert.Equal(new DateTime(2026, 12, 11, 8, 0, 0),
            ScheduleCalculator.NextOccurrence(t, new DateTime(2026, 12, 10, 8, 0, 0)));
    }

    [Fact]
    public void IsDue_AfterTimeAndNotYetFiredToday()
    {
        var entry = new ScheduleEntry { TimeOfDay = "08:00" };
        Assert.False(ScheduleCalculator.IsDue(entry, new DateTime(2026, 12, 10, 7, 59, 0)));
        Assert.True(ScheduleCalculator.IsDue(entry, new DateTime(2026, 12, 10, 9, 0, 0)));

        entry.LastFiredAt = new DateTimeOffset(new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Local));
        Assert.False(ScheduleCalculator.IsDue(entry, new DateTime(2026, 12, 10, 9, 0, 0)));
    }

    [Fact]
    public void CatchUp_OnlyWhenPolicyEnabledAndMissed()
    {
        var now = new DateTime(2026, 12, 10, 6, 0, 0);
        var noPolicy = new ScheduleEntry { TimeOfDay = "08:00", RunOnMissedTrigger = false };
        var policy = new ScheduleEntry { TimeOfDay = "08:00", RunOnMissedTrigger = true };
        Assert.False(ScheduleCalculator.ShouldCatchUpMissed(noPolicy, now));
        Assert.True(ScheduleCalculator.ShouldCatchUpMissed(policy, now));

        policy.LastFiredAt = new DateTimeOffset(new DateTime(2026, 12, 9, 8, 5, 0, DateTimeKind.Local));
        // Tiré hier après l'échéance : pas de rattrapage.
        Assert.False(ScheduleCalculator.ShouldCatchUpMissed(policy, now.ToLocalTime()));
    }

    [Fact]
    public void Webhook_SSRF_AndHttpsGuards()
    {
        var httpRule = new AutomationRule
        {
            ActionType = ActionType.Webhook,
            ParamsJson = """{"url":"http://example.com/hook"}""",
        };
        Assert.Contains(AutomationValidator.Validate(httpRule), e => e.Contains("https"));

        var privateRule = new AutomationRule
        {
            ActionType = ActionType.Webhook,
            ParamsJson = """{"url":"https://192.168.1.50:11434/api"}""",
        };
        Assert.Contains(AutomationValidator.Validate(privateRule), e => e.Contains("SSRF"));

        var localOptIn = new AutomationRule
        {
            ActionType = ActionType.Webhook,
            ParamsJson = """{"url":"http://localhost:11434/api","allowHttp":true,"allowPrivateHost":true}""",
        };
        Assert.Empty(AutomationValidator.Validate(localOptIn));

        Assert.True(AutomationValidator.IsPrivateOrLoopbackHost("10.0.0.5"));
        Assert.True(AutomationValidator.IsPrivateOrLoopbackHost("172.20.1.1"));
        Assert.False(AutomationValidator.IsPrivateOrLoopbackHost("172.32.0.1"));
        Assert.False(AutomationValidator.IsPrivateOrLoopbackHost("api.example.com"));
    }

    [Fact]
    public void PowerShellFile_RequiresApprovedHash()
    {
        var rule = new AutomationRule
        {
            ActionType = ActionType.PowerShellFile,
            ParamsJson = """{"filePath":"C:\\Scripts\\a.ps1"}""",
        };
        // Aucun hash approuvé : refus.
        Assert.Contains(AutomationValidator.Validate(rule), e => e.Contains("non approuvé"));

        var approved = new Dictionary<string, string> { [@"C:\Scripts\a.ps1"] = "abc123" };
        var errors = AutomationValidator.Validate(rule, approved, _ => "ABC123");
        Assert.DoesNotContain(errors, e => e.Contains("non approuvé"));

        var changed = AutomationValidator.Validate(rule, approved, _ => "deadbeef");
        Assert.Contains(changed, e => e.Contains("non approuvé"));
    }

    [Fact]
    public void PluginManifest_TraversalRejected()
    {
        string json = """{"id":"gpu.monitor","name":"GPU","version":"1.0.0","entryPoint":"../evil.ps1","permissions":["gpu.read","bogus"]}""";
        Assert.False(PluginManifest.TryParse(json, out _, out var errors));
        Assert.Contains(errors, e => e.Contains(".."));
        Assert.Contains(errors, e => e.Contains("bogus"));

        string ok = """{"id":"gpu.monitor","name":"GPU","version":"1.0.0","entryPoint":"main.ps1","permissions":["gpu.read"]}""";
        Assert.True(PluginManifest.TryParse(ok, out var manifest, out _));
        Assert.NotNull(manifest);
    }

    [Fact]
    public void Ipc_RoundTripAndVersionGuard()
    {
        var msg = new IpcMessage(IpcKinds.Ping, """{"x":1}""");
        var back = IpcMessage.TryDeserialize(IpcMessage.Serialize(msg));
        Assert.NotNull(back);
        Assert.Equal(IpcKinds.Ping, back!.Kind);

        Assert.Null(IpcMessage.TryDeserialize("""{"Kind":"ping","ProtocolVersion":"999"}"""));
        Assert.Null(IpcMessage.TryDeserialize("not json"));
    }
}
