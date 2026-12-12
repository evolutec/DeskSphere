using System.ComponentModel;
using System.Windows.Media;
using DeskSphere.Core;

namespace DeskSphere.App;

/// <summary>
/// Ligne de l'onglet Icônes : vraie icône du fichier + nom, cochable si déplaçable (kind=User),
/// position mémorisée affichée, boutons de gestion individuelle (mémoriser/restaurer CET icône).
/// </summary>
public sealed class IconCatalogViewModel : INotifyPropertyChanged
{
    private bool _visible;
    private string _positionText;

    public IconCatalogViewModel(DesktopCatalogItem item, bool visible, ImageSource? icon = null,
        string? positionText = null, bool canManagePosition = false, bool isAvailable = true)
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
        DisplayName = name + (Kind == DesktopItemKind.Public ? " (public)" : "") +
            (isAvailable ? "" : " (fichier introuvable)");
        _visible = visible;
        _positionText = positionText ?? "—";
        CanManagePosition = canManagePosition;
    }

    public string ItemKey { get; }
    public DesktopItemKind Kind { get; }
    public string FileName { get; }
    /// <summary>Nom dans le snapshot Explorer (sans .lnk, sans « (public) ») : clé des layouts.</summary>
    public string SnapshotName { get; }
    public string DisplayName { get; }
    /// <summary>Vraie icône extraite du fichier (raccourci → icône de sa cible via le shell), null si extraction impossible.</summary>
    public ImageSource? Icon { get; }
    /// <summary>Les icônes du Bureau public sont toujours visibles et non décochables.</summary>
    public bool CanToggle => Kind == DesktopItemKind.User;
    /// <summary>Capture/restauration individuelle possibles seulement quand le profil sélectionné est le profil actif (l'écran montre ses icônes).</summary>
    public bool CanManagePosition { get; }

    /// <summary>Position mémorisée pour ce profil (« (x, y) » ou « — » si jamais capturée).</summary>
    public string PositionText
    {
        get => _positionText;
        set
        {
            if (_positionText == value) return;
            _positionText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PositionText)));
        }
    }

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
