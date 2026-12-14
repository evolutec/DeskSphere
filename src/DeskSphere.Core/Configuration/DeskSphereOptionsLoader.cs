using Microsoft.Extensions.Configuration;

namespace DeskSphere.Core.Configuration;

/// <summary>
/// Charge les <see cref="DeskSphereOptions"/> : valeurs par défaut, puis appsettings.json
/// (optionnel, racine = dossier de l'exécutable), puis variables d'environnement DESKSPHERE_*.
/// </summary>
public static class DeskSphereOptionsLoader
{
    public static DeskSphereOptions Load(string? basePath = null)
    {
        var root = basePath ?? AppContext.BaseDirectory;
        var config = new ConfigurationBuilder()
            .SetBasePath(root)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables("DESKSPHERE_")
            .Build();

        var options = new DeskSphereOptions();
        config.Bind(DeskSphereOptions.SectionName, options);

        if (options.Logging.RetentionDays < 1) options.Logging.RetentionDays = 7;
        if (string.IsNullOrWhiteSpace(options.Service.PipeName)) options.Service.PipeName = "DeskSphere.Service";
        if (string.IsNullOrWhiteSpace(options.Ui.Theme)) options.Ui.Theme = "Dark";
        if (string.IsNullOrWhiteSpace(options.Ui.Accent)) options.Ui.Accent = "#6366F1";
        if (string.IsNullOrWhiteSpace(options.Ui.Bundle)) options.Ui.Bundle = "Classique";
        options.Ui.Language = options.Ui.Language?.Trim() ?? "";
        // Le binder transforme un JSON null en chaîne vide pour les string : normaliser ici.
        if (string.IsNullOrWhiteSpace(options.Paths.DatabaseFile)) options.Paths.DatabaseFile = null;
        return options;
    }
}
