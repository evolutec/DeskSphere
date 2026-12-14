using System.ComponentModel;
using System.Windows.Media;
using DeskSphere.Core;

namespace DeskSphere.App;

/// <summary>
/// Tuile de la grille de l'onglet Icônes : vraie icône du fichier + nom tronqué
/// à 10 caractères (tooltip = nom complet), cochable si déplaçable (kind=User).
/// </summary>
public sealed class IconCatalogViewModel : INotifyPropertyChanged
{
    private bool _visible;

    public IconCatalogViewModel(DesktopCatalogItem item, bool visible, ImageSource? icon = null,
        bool isAvailable = true)
    {
        ItemKey = item.ItemKey;
        Kind = item.Kind;
        FileName = item.FileName;
        Icon = icon;
        string name = item.FileName;
        if (name.EndsWith(".lnk", System.StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        // Nom tel que lu dans le SysListView32 d'Explorer : extension masquée (.lnk, .txt…)
        SnapshotName = System.IO.Path.GetFileNameWithoutExtension(item.FileName);
        FullDisplayName = name + (Kind == DesktopItemKind.Public ? " (public)" : "") +
            (isAvailable ? "" : " (fichier introuvable)");
        // Grille : nom limité à 10 caractères pour ne jamais déborder de la tuile.
        DisplayName = Truncate(name, 10);
        _visible = visible;
    }

    private static string Truncate(string s, int maxLength) =>
        s.Length <= maxLength ? s : s[..(maxLength - 1)] + "…";

    public string ItemKey { get; }
    public DesktopItemKind Kind { get; }
    public string FileName { get; }
    /// <summary>Nom dans le snapshot Explorer (sans .lnk, sans « (public) ») : clé des layouts.</summary>
    public string SnapshotName { get; }
    /// <summary>Nom court affiché dans la tuile (10 caractères max).</summary>
    public string DisplayName { get; }
    /// <summary>Nom complet (avec suffixes « (public) » / « (fichier introuvable) »), pour le tooltip.</summary>
    public string FullDisplayName { get; }
    /// <summary>Vraie icône extraite du fichier (raccourci → icône de sa cible via le shell), null si extraction impossible.</summary>
    public ImageSource? Icon { get; }
    /// <summary>Les icônes du Bureau public sont toujours visibles et non décochables.</summary>
    public bool CanToggle => Kind == DesktopItemKind.User;

    public bool Visible
    {
        get => _visible;
        set
        {
            if (_visible == value) return;
            _visible = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Visible)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
