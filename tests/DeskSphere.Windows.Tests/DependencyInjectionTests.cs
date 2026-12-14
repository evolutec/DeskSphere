using DeskSphere.Windows.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DeskSphere.Windows.Tests;

/// <summary>Smoke DI (1.3) : les 4 services Windows se résolvent en singletons.</summary>
public sealed class DependencyInjectionTests
{
    [Fact]
    public void AddDeskSphereWindows_ResolvesServices()
    {
        var services = new ServiceCollection();
        services.AddDeskSphereWindows();
        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<VirtualDesktopService>());
        Assert.NotNull(provider.GetRequiredService<IconLayoutService>());
        Assert.NotNull(provider.GetRequiredService<IconVisibilityService>());
        Assert.NotNull(provider.GetRequiredService<DesktopFolderService>());
        Assert.Same(
            provider.GetRequiredService<VirtualDesktopService>(),
            provider.GetRequiredService<VirtualDesktopService>());
        provider.GetRequiredService<VirtualDesktopService>().Dispose();
    }
}
