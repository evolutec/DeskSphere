using System.ComponentModel;
using System.Windows.Media;

namespace DeskSphere.App;

/// <summary>
/// Ligne de l'onglet Barre des tâches : un élément candidat à l'épinglage
/// (raccourci actuellement épinglé sous Windows ou déjà enregistré dans le profil),
/// sa vraie icône, et l'état coché = épinglé pour le profil sélectionné.
/// </summary>
public sealed class TaskbarPinItemViewModel : INotifyPropertyChanged
{
    private bool _pinned;

    public TaskbarPinItemViewModel(string path, bool pinned, ImageSource? icon = null, bool canRemove = true, string? displayName = null, string? appId = null)
    {
        Path = path;
        AppId = appId;
        Icon = icon;
        CanRemove = canRemove;
        DisplayName = !string.IsNullOrWhiteSpace(displayName) ? displayName : DisplayNameFor(path);
        _pinned = pinned;
    }

    /// <summary>Nom affiché : nom de fichier sans extension (les .lnk épinglés n'en ont pas dans la taskbar).</summary>
    public static string DisplayNameFor(string path)
    {
        // Épinglage AUMID (shell:AppsFolder\<AUMID>) : pas de nom de fichier lisible,
        // le nom d'affichage AppsFolder est fourni par l'appelant quand il est connu.
        const string appsFolderPrefix = @"shell:AppsFolder\";
        if (path.StartsWith(appsFolderPrefix, System.StringComparison.OrdinalIgnoreCase))
            return path[appsFolderPrefix.Length..];
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    /// <summary>Chemin stocké dans <c>DesktopProfile.PinnedTaskbarItems</c> et passé à Pin-Taskbar.</summary>
    public string Path { get; }

    /// <summary>
    /// AppID (AUMID) connu pour cet élément : soit le candidat est la forme AUMID elle-même,
    /// soit le blob Taskband relie sa forme .lnk à cette application UWP/Store.
    /// Un même épinglage peut exister sous les deux formes (ex. « Copilot.lnk » créé par
    /// Pin-Taskbar ET « shell:AppsFolder\Microsoft.MicrosoftOfficeHub_…!… » stocké en profil) :
    /// l'AppId permet de les dédupliquer et de retrouver l'enregistrement du profil dans les deux cas.
    /// </summary>
    public string? AppId { get; }

    public string DisplayName { get; }

    /// <summary>Icône extraite du fichier (raccourci → icône de sa cible via le shell), null si indisponible.</summary>
    public ImageSource? Icon { get; }

    /// <summary>
    /// Retirable de la liste : faux pour les éléments réellement épinglés sous Windows
    /// (dossier User Pinned), qui réapparaîtraient au prochain chargement ; vrai pour les
    /// éléments ajoutés à la main via « Ajouter une application… ».
    /// </summary>
    public bool CanRemove { get; }

    /// <summary>Cocher = l'élément fait partie des épinglages du profil sélectionné.</summary>
    public bool Pinned
    {
        get => _pinned;
        set
        {
            if (_pinned == value) return;
            _pinned = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Pinned)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
