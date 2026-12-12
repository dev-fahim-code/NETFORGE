using System.Windows.Controls;

namespace NETFORGE;

/// <summary>The "Game region diagnostic" card on the Diagnostics page. All logic is in <see cref="RegionTestViewModel"/>.</summary>
public partial class RegionTestView : UserControl
{
    private RegionTestViewModel? _vm;

    public RegionTestView() => InitializeComponent();

    public void Initialize(PageContext context)
    {
        _vm = new RegionTestViewModel(context);
        DataContext = _vm;
    }

    /// <summary>The last region ranking, for the health report.</summary>
    public IReadOnlyList<string> LastRankLines => _vm?.LastRankLines ?? Array.Empty<string>();
}
