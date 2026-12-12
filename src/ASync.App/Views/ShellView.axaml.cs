using Avalonia;
using Avalonia.Controls;

namespace ASync.App.Views;

public partial class ShellView : UserControl
{
    public ShellView()
    {
        InitializeComponent();
        // Covers share one scroll viewer: each opens at its top.
        CoverHost.PropertyChanged += (_, e) =>
        {
            if (e.Property == ContentControl.ContentProperty) CoverScroll.Offset = default;
        };
    }
}
