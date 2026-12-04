using System;
using Avalonia.Data;
using Avalonia.Markup.Xaml;

namespace ChipForge.Gui;

/// <summary>
/// Localization markup extension: <c>Text="{l:T Convert}"</c> instead of the verbose
/// <c>{ReflectionBinding [Convert], Source={x:Static local:Loc.Instance}}</c>.
/// Produces a live binding, so language switches update the UI immediately.
/// </summary>
public sealed class TExtension : MarkupExtension
{
    public TExtension() { }
    public TExtension(string key) => Key = key;

    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new ReflectionBinding($"[{Key}]") { Source = Loc.Instance, Mode = BindingMode.OneWay };
}
