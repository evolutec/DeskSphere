using System;
using System.Windows.Data;
using System.Windows.Markup;

namespace DeskSphere.App.Localization;

/// <summary>
/// Extension XAML de traduction : <c>Text="{loc:Loc Tab_Profile}"</c>.
/// Retourne un Binding OneWay vers l'indexeur de <see cref="LocStrings"/>,
/// qui se rafraîchit dès que la langue change (y compris dans les DataTemplates).
/// </summary>
public sealed class LocExtension : MarkupExtension
{
    public LocExtension()
    {
    }

    public LocExtension(string key) => Key = key;

    /// <summary>Clé de la chaîne dans Strings*.resx.</summary>
    [ConstructorArgument("key")]
    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider)
    => new Binding
    {
        Source = LocStrings.Instance,
        Path = new System.Windows.PropertyPath($"[{Key}]"),
        Mode = BindingMode.OneWay,
    }.ProvideValue(serviceProvider);
}
