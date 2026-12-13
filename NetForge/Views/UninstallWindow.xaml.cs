using System.Windows;

namespace NETFORGE;

/// <summary>Modal window for "Uninstall NETFORGE". The steps and the safety rules are in <see cref="UninstallViewModel"/>.</summary>
public partial class UninstallWindow : Window
{
    public UninstallWindow()
    {
        InitializeComponent();
        FontFamily = AppFonts.Ui;                 // the same embedded font as the main window (falls back to Segoe UI)
        var viewModel = new UninstallViewModel();
        viewModel.CloseRequested += ok => DialogResult = ok;
        DataContext = viewModel;
        SourceInitialized += (_, _) => TitleBar.Apply(this);
    }
}
