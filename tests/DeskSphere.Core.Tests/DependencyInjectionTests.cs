using DeskSphere.Core.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DeskSphere.Core.Tests;

public sealed class DependencyInjectionTests : IDisposable
{
    private readonly string _dir;
    private readonly string _dbPath;

    public DependencyInjectionTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "desksphere-di-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "config.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* verrous SQLite transitoires */ }
    }

    [Fact]
    public void AddDeskSphereCore_ResolvesSingletonStore()
    {
        var services = new ServiceCollection();
        services.AddDeskSphereCore(basePath: _dir, o => o.Paths.DatabaseFile = _dbPath);
        using var provider = services.BuildServiceProvider();

        var first = provider.GetRequiredService<DeskStore>();
        var second = provider.GetRequiredService<DeskStore>();
        Assert.Same(first, second);

        first.UpsertProfile(new DesktopProfile { Name = "DI", Slug = "di" });
        Assert.NotNull(first.GetProfile("di"));
    }
}
