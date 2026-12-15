using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace ASync.App.Controls;

/// <summary>
/// A small ⓘ next to a label or a heading: a tap or click shows <see cref="Text"/> in a flyout. Explanations live here
/// instead of under every field, so the screens stay short; what needs doing (a problem, a missing permission) stays
/// visible text. Hides itself while <see cref="Text"/> is empty. Styled by <c>Button.info</c> and
/// <c>FlyoutPresenter.info</c> (Theme/Controls.axaml).
/// </summary>
public class InfoButton : Button
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<InfoButton, string?>(nameof(Text));

    /// <summary>The explanation shown when the button is pressed.</summary>
    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>The flyout's text block (tests read it without opening the flyout).</summary>
    public TextBlock TextBlock { get; }

    protected override Type StyleKeyOverride => typeof(Button);

    public InfoButton()
    {
        Classes.Add("info");
        var icon = new PathIcon { Width = 15, Height = 15 };
        icon.Bind(PathIcon.DataProperty, this.GetResourceObservable("InfoGlyph", o => o as Geometry));
        Content = icon;
        TextBlock = new TextBlock { TextWrapping = TextWrapping.Wrap };
        TextBlock.Bind(TextBlock.TextProperty, this.GetObservable(TextProperty));
        var flyout = new Flyout { Content = TextBlock, Placement = PlacementMode.BottomEdgeAlignedLeft };
        flyout.FlyoutPresenterClasses.Add("info");
        Flyout = flyout;
        AutomationProperties.SetName(this, "More information");
        IsVisible = false;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty) IsVisible = !string.IsNullOrWhiteSpace(Text);
    }
}
