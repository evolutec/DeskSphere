using DeskSphere.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DeskSphere.Core.DependencyInjection;

/// <summary>
/// Enregistrement DI du moteur DeskSphere (1.3) : options applicatives + DeskStore singleton.
/// AddDeskSphereOptions seul convient au service Windows (Session 0 : aucune base utilisateur).
/// </summary>
public static class CoreServiceCollectionExtensions
{
    public static IServiceCollection AddDeskSphereOptions(
        this IServiceCollection services, string? basePath = null, Action<DeskSphereOptions>? configure = null)
    {
        var options = DeskSphereOptionsLoader.Load(basePath);
        configure?.Invoke(options);
        services.AddSingleton(options);
        return services;
    }

    /// <summary>Options + DeskStore singleton (créé paresseusement, chemin lu dans les options).</summary>
    public static IServiceCollection AddDeskSphereCore(
        this IServiceCollection services, string? basePath = null, Action<DeskSphereOptions>? configure = null)
    {
        services.AddDeskSphereOptions(basePath, configure);
        services.AddSingleton(sp => new DeskStore(sp.GetRequiredService<DeskSphereOptions>().Paths.DatabaseFile));
        return services;
    }
}
