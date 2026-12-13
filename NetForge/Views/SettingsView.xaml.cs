using System.Windows.Controls;
using System.Windows.Input;

namespace NETFORGE;

/// <summary>The Settings page. All logic is in <see cref="SettingsViewModel"/>; MainWindow subscribes to its events.</summary>
public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    /// <summary>The view model, so MainWindow can listen to theme / refresh / reset / uninstall events.</summary>
    public SettingsViewModel? ViewModel { get; private set; }

    /// <summary>Called once by MainWindow, before the page is first shown.</summary>
    public void Initialize(PageContext context)
    {
        ViewModel = new SettingsViewModel(context);
        DataContext = ViewModel;
    }

    // Enter applies the refresh interval, like leaving the box does.
    private void RefreshSeconds_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox box)
            box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
    }
}
