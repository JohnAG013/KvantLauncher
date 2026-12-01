using System;
using System.Windows.Markup;

namespace KVANTLauncher.Services;

/// <summary>
/// L7: разметка для локализованных строк в XAML:
///   Text="{loc:Loc ElyLogin_Title}"
/// эквивалентно
///   Text="{Binding [ElyLogin_Title], Source={x:Static loc:Localization.Instance}}"
/// и обновляется живьём при смене языка.
/// </summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class LocExtension : MarkupExtension
{
    public string Key { get; set; }

    public LocExtension() => Key = "";

    public LocExtension(string key) => Key = key;

    public override object ProvideValue(IServiceProvider serviceProvider)
        // Mode=OneWay обязателен: у некоторых DP (например Run.Text) default = TwoWay,
        // а индексатор Localization read-only — WPF бросает InvalidOperationException.
        => new System.Windows.Data.Binding($"[{Key}]")
        {
            Source = Localization.Instance,
            Mode = System.Windows.Data.BindingMode.OneWay
        }.ProvideValue(serviceProvider);
}
