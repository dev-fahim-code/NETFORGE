using System.Windows;
using System.Windows.Controls;

namespace NETFORGE;

/// <summary>The DNS Manager page. All logic is in <see cref="DnsManagerViewModel"/>; MainWindow only feeds it the adapter list.</summary>
public partial class DnsManagerView : UserControl
{
    private DnsManagerViewModel? _vm;

    public DnsManagerView()
    {
        InitializeComponent();
        IsVisibleChanged += OnVisibleChanged;
    }

    /// <summary>Called once by MainWindow, before the page is first shown.</summary>
    public void Initialize(PageContext context)
    {
        _vm = new DnsManagerViewModel(context);
        DataContext = _vm;
    }

    /// <summary>Called after every network read with the adapter names (and the one carrying the internet).</summary>
    public void SetAdapters(IReadOnlyList<string> names, string? primary) => _vm?.SetAdapters(names, primary);

    /// <summary>The last speed ranking, for the health report.</summary>
    public IReadOnlyList<string> LastRankLines => _vm?.LastRankLines ?? Array.Empty<string>();

    /// <summary>Shows the defaults again after "Reset settings".</summary>
    public void ReloadFromSettings() => _vm?.ReloadFromSettings();

    // Opening the page re-reads the active DNS, so changes made outside NETFORGE show up.
    private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && _vm != null) _ = _vm.RefreshActiveAsync();
    }
}
