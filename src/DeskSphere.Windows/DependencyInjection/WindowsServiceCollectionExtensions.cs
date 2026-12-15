using Microsoft.Extensions.DependencyInjection;

namespace DeskSphere.Windows.DependencyInjection;

/// <summary>
/// Enregistrement DI des services Windows (1.3). Singletons : VirtualDesktopService met en
/// cache son probing COM ; les autres services sont sans état de session.
/// WallpaperService reste statique (fonction pure COM) et ScheduleCalculator aussi (Core).
/// </summary>
public static class WindowsServiceCollectionExtensions
{
    public static IServiceCollection AddDeskSphereWindows(this IServiceCollection services)
    {
        services.AddSingleton<VirtualDesktopService>();
        services.AddSingleton<IconLayoutService>();
        services.AddSingleton<IconVisibilityService>();
        services.AddSingleton<DesktopFolderService>();
        services.AddSingleton<ITaskbarPinService, TaskbarPinService>();
        return services;
    }
}
