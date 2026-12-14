using DeskSphere.Core.Configuration;
using Xunit;

namespace DeskSphere.Core.Tests;

public sealed class ConfigurationTests : IDisposable
{
    private readonly string _dir;

    public ConfigurationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "desksphere-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* nettoyé par l'OS */ }
    }

    [Fact]
    public void Load_WithoutFile_ReturnsDefaults()
    {
        var options = DeskSphereOptionsLoader.Load(_dir);
        Assert.Equal(7, options.Logging.RetentionDays);
        Assert.Equal("Dark", options.Ui.Theme);
        Assert.Equal("#6366F1", options.Ui.Accent);
        Assert.Equal("Classique", options.Ui.Bundle);
        Assert.Equal("", options.Ui.Language); // vide = détecter depuis Windows
        Assert.Equal("DeskSphere.Service", options.Service.PipeName);
        Assert.Null(options.Paths.DatabaseFile);
    }

    [Fact]
    public void Load_WithAppsettings_BindsValues()
    {
        File.WriteAllText(Path.Combine(_dir, "appsettings.json"),
            """{ "DeskSphere": { "Logging": { "RetentionDays": 3 }, "Ui": { "Theme": "Clair" } } }""");
        var options = DeskSphereOptionsLoader.Load(_dir);
        Assert.Equal(3, options.Logging.RetentionDays);
        Assert.Equal("Clair", options.Ui.Theme);
        Assert.Equal("#6366F1", options.Ui.Accent); // défaut conservé
    }

    [Fact]
    public void Load_InvalidRetention_ClampedToDefault()
    {
        File.WriteAllText(Path.Combine(_dir, "appsettings.json"),
            """{ "DeskSphere": { "Logging": { "RetentionDays": 0 } } }""");
        var options = DeskSphereOptionsLoader.Load(_dir);
        Assert.Equal(7, options.Logging.RetentionDays);
    }

    [Fact]
    public void Load_WithAppsettings_BindsLanguage()
    {
        File.WriteAllText(Path.Combine(_dir, "appsettings.json"),
            """{ "DeskSphere": { "Ui": { "Language": " es-ES " } } }""");
        var options = DeskSphereOptionsLoader.Load(_dir);
        Assert.Equal("es-ES", options.Ui.Language); // trim du loader, normalisation par AppCulture
    }

    [Fact]
    public void Load_JsonNullDatabaseFile_NormalizedToNull()
    {
        // Le binder convertit un null JSON en "" pour un string : le loader doit renormaliser,
        // sinon DeskStore reçoit un chemin vide (crash démarrage réel constaté).
        File.WriteAllText(Path.Combine(_dir, "appsettings.json"),
            """{ "DeskSphere": { "Paths": { "DatabaseFile": null } } }""");
        var options = DeskSphereOptionsLoader.Load(_dir);
        Assert.Null(options.Paths.DatabaseFile);
    }
}
