using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace NETFORGE;

/// <summary>
/// Shows one running operation cleanly: an animated spinner, the current stage, a progress bar, the results, and the
/// detailed log behind a "See more" link. Everything it shows comes from an <see cref="OperationViewModel"/>
/// (its DataContext); this file only moves lines into the two text boxes and keeps the panel in view.
/// </summary>
public partial class OperationPanel : UserControl
{
    private OperationViewModel? _vm;

    public OperationPanel()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => UpdateSpinner();     // the page was shown again (tabs are swapped in and out)
        Unloaded += (_, _) => SpinRotate.BeginAnimation(RotateTransform.AngleProperty, null);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.Started -= Reveal;
            _vm.Cleared -= OnCleared;
            _vm.ResultLine -= OnResultLine;
            _vm.DetailLine -= OnDetailLine;
            _vm.Finished -= OnFinished;
            _vm.Failed -= OnFailed;
        }
        _vm = e.NewValue as OperationViewModel;
        if (_vm != null)
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
            _vm.Started += Reveal;
            _vm.Cleared += OnCleared;
            _vm.ResultLine += OnResultLine;
            _vm.DetailLine += OnDetailLine;
            _vm.Finished += OnFinished;
            _vm.Failed += OnFailed;
        }
        UpdateSpinner();
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OperationViewModel.IsRunning)) UpdateSpinner();
    }

    private void UpdateSpinner()
    {
        if (_vm is { IsRunning: true } && IsLoaded)
        {
            var spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever };
            SpinRotate.BeginAnimation(RotateTransform.AngleProperty, spin);
        }
        else SpinRotate.BeginAnimation(RotateTransform.AngleProperty, null);   // not running: no animation, no CPU
    }

    private void OnCleared()
    {
        ResultBox.Clear();
        DetailBox.Clear();
    }

    private void OnResultLine(string line) => ResultBox.AppendText(line + Environment.NewLine);

    private void OnDetailLine(string line)
    {
        DetailBox.AppendText(line + Environment.NewLine);
        DetailBox.ScrollToEnd();
    }

    private void OnFinished(string action)
    {
        ResultBox.Finish(action);
        Reveal();
    }

    private void OnFailed(string action, bool cancelled)
    {
        ResultBox.Fail(action, cancelled);
        Reveal();
    }

    /// <summary>
    /// Scrolls the page so this panel is fully visible (only when part of it is hidden), so progress and results are
    /// never left below the fold. If the panel is taller than the window, its top edge is aligned with the top of the page.
    /// </summary>
    private void Reveal()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            try
            {
                if (!IsVisible) return;
                DependencyObject? p = VisualTreeHelper.GetParent(this);
                while (p != null && p is not ScrollViewer) p = VisualTreeHelper.GetParent(p);
                if (p is not ScrollViewer viewer) return;

                double top = TransformToAncestor(viewer).Transform(new Point(0, 0)).Y;
                if (top >= 0 && top + ActualHeight <= viewer.ViewportHeight) return;   // already fully in view
                viewer.ScrollToVerticalOffset(Math.Max(0, viewer.VerticalOffset + top - 8));
            }
            catch (InvalidOperationException) { /* not part of the visual tree right now */ }
        }));
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => ResultBox.CopyToClipboard();

    private void Save_Click(object sender, RoutedEventArgs e) => ResultBox.SaveWithDialog(_vm?.Name ?? "output");

    private void Clear_Click(object sender, RoutedEventArgs e) => _vm?.Reset();
}
