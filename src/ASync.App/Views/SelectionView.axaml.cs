using ASync.App.ViewModels;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ASync.App.Views;

public partial class SelectionView : UserControl
{
    public SelectionView() => InitializeComponent();

    /// <summary>Choosing some instead of everything opens the list at once while nothing is ticked yet.</summary>
    private void OnChooseSome(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SelectionViewModel { ChooseSome: true, CanChoose: true } vm && !vm.Choices.Any(c => c.IsChecked)) vm.ChooseList();
    }
}
