using DeskSphere.Windows;
using Xunit;

namespace DeskSphere.Windows.Tests;

/// <summary>
/// TryRemoveDesktop (suppression du bureau virtuel lié à un profil) :
/// jamais d'exception propagée, false propre sur les configurations non supportées.
/// </summary>
public sealed class VirtualDesktopServiceTests
{
    [Fact]
    public void TryRemoveDesktop_UnsupportedBuild_ReturnsFalse()
    {
        using var svc = new VirtualDesktopService(buildOverride: 19041);
        Assert.False(svc.TryRemoveDesktop(Guid.NewGuid()));
    }

    [Fact]
    public void TryRemoveDesktop_Build22000_ReturnsFalse()
    {
        // Famille 22000 = lecture seule dans DeskSphere : RemoveDesktop n'y est pas déclaré.
        using var svc = new VirtualDesktopService(buildOverride: 22000);
        Assert.False(svc.TryRemoveDesktop(Guid.NewGuid()));
    }

    [Fact]
    public void TryRemoveDesktop_EmptyGuid_ReturnsFalse()
    {
        using var svc = new VirtualDesktopService(buildOverride: 26100);
        Assert.False(svc.TryRemoveDesktop(Guid.Empty));
    }
}
