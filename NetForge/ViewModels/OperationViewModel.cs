namespace NETFORGE;

public enum OpState { Idle, Running, Done, Failed, Cancelled }

/// <summary>
/// The state behind one <see cref="OperationPanel"/>: what is running now (stage text, progress bar), the results that
/// stay on screen, and the detailed log that is kept behind the "See more" link. One instance per page.
/// </summary>
public sealed class OperationViewModel : ObservableObject
{
    private readonly Func<string, Func<Task<bool>>, Task<bool>> _guard;
    private OpState _state = OpState.Idle;
    private string _stage = "";
    private string _sub = "";
    private double _percent;
    private bool _indeterminate;
    private bool _showDetails;
    private int _detailCount;
    private bool _hasResults;
    private bool _sawFailure;
    private DateTime _started;

    /// <param name="guard">The app-wide "one operation at a time" gate (PageContext.RunGuarded).</param>
    /// <param name="name">Short page name, used as the default file name when the results are saved.</param>
    public OperationViewModel(Func<string, Func<Task<bool>>, Task<bool>> guard, string name)
    {
        _guard = guard;
        Name = name;
    }

    public string Name { get; }

    // ---- raised for the panel, which owns the two colour-coded text boxes
    public event Action? Started;
    public event Action? Cleared;
    public event Action<string>? ResultLine;
    public event Action<string>? DetailLine;
    public event Action<string>? Finished;           // action name
    public event Action<string, bool>? Failed;       // action name, cancelled

    // ---- bound state
    public OpState State
    {
        get => _state;
        private set
        {
            if (!Set(ref _state, value)) return;
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(ShowStatus));
            OnPropertyChanged(nameof(HasActivity));
            OnPropertyChanged(nameof(ShowPercent));
            OnPropertyChanged(nameof(StateIcon));
        }
    }

    public bool IsRunning => _state == OpState.Running;
    public bool ShowStatus => _state != OpState.Idle;
    public bool HasActivity => _state != OpState.Idle || _hasResults;
    public string StateIcon => _state switch { OpState.Done => "✔", OpState.Failed => "✖", OpState.Cancelled => "!", _ => "" };

    public string Stage { get => _stage; private set => Set(ref _stage, value); }
    public string Sub { get => _sub; private set => Set(ref _sub, value); }

    public double Percent
    {
        get => _percent;
        private set
        {
            if (!Set(ref _percent, value)) return;
            OnPropertyChanged(nameof(PercentText));
        }
    }

    public string PercentText => $"{_percent:0}%";

    public bool IsIndeterminate
    {
        get => _indeterminate;
        private set
        {
            if (!Set(ref _indeterminate, value)) return;
            OnPropertyChanged(nameof(ShowPercent));
        }
    }

    public bool ShowPercent => IsRunning && !_indeterminate;

    public bool HasResults
    {
        get => _hasResults;
        private set
        {
            if (!Set(ref _hasResults, value)) return;
            OnPropertyChanged(nameof(HasActivity));
        }
    }

    public bool HasDetails => _detailCount > 0;

    public int DetailCount
    {
        get => _detailCount;
        private set
        {
            if (!Set(ref _detailCount, value)) return;
            OnPropertyChanged(nameof(HasDetails));
            OnPropertyChanged(nameof(DetailsLabel));
        }
    }

    /// <summary>The "See more" link. Hidden (false) by default, so the page shows the clean result, not the log.</summary>
    public bool ShowDetails
    {
        get => _showDetails;
        set
        {
            if (!Set(ref _showDetails, value)) return;
            OnPropertyChanged(nameof(DetailsLabel));
        }
    }

    public string DetailsLabel => _showDetails ? "See less" : $"See more  ({_detailCount} log lines)";

    // ---- running an operation

    /// <summary>
    /// Runs <paramref name="work"/> under the app-wide gate and shows its progress. The work reports through
    /// <see cref="Report"/> / <see cref="Busy"/>, writes results with <see cref="Result"/> and the log with <see cref="Detail"/>.
    /// An exception is shown as a failure (a declined UAC prompt as "cancelled"); it is not rethrown.
    /// Returns true when the work completed, false when it failed or another operation was already running.
    /// </summary>
    public Task<bool> RunAsync(string action, Func<Task> work, bool clear = true) =>
        _guard(action, async () =>
        {
            Begin(clear);
            try
            {
                await work();
                Complete(action);
                return true;
            }
            catch (Exception ex)
            {
                Fail(action, ex);
                return false;
            }
        });

    /// <summary>Progress with a known size: <paramref name="done"/> of <paramref name="total"/> finished, now working on <paramref name="stage"/>.</summary>
    public void Report(int done, int total, string stage)
    {
        IsIndeterminate = false;
        Percent = total <= 0 ? 0 : Math.Clamp(done * 100.0 / total, 0, 100);
        if (!string.IsNullOrEmpty(stage)) Stage = stage;
        Sub = $"{Math.Min(done, total)} of {total} done  ·  {(DateTime.Now - _started).TotalSeconds:0} s";
    }

    /// <summary>Progress with no known size (an animated bar and the stage text).</summary>
    public void Busy(string stage)
    {
        IsIndeterminate = true;
        Stage = stage;
        Sub = "";
    }

    /// <summary>One line of the result (ranking rows, summary, what was applied). Always visible.</summary>
    public void Result(string line)
    {
        if (OutputBox.IsFailLine(line)) _sawFailure = true;
        HasResults = true;
        ResultLine?.Invoke(line);
    }

    /// <summary>One line of the detailed log ("Testing X...", "Skipping ..."). Only shown after "See more".</summary>
    public void Detail(string line)
    {
        DetailCount++;
        DetailLine?.Invoke(line);
    }

    /// <summary>Shows a short message (for example "Select a network adapter first.") without starting anything.</summary>
    public void ShowMessage(string line)
    {
        Reset();
        Result(line);
    }

    /// <summary>Clears results, log and status; the panel hides itself.</summary>
    public void Reset()
    {
        _sawFailure = false;
        Cleared?.Invoke();
        HasResults = false;
        DetailCount = 0;
        ShowDetails = false;
        IsIndeterminate = false;
        Percent = 0;
        Stage = "";
        Sub = "";
        State = OpState.Idle;
    }

    private void Begin(bool clear)
    {
        if (clear) Reset();
        _started = DateTime.Now;
        _sawFailure = false;
        IsIndeterminate = true;
        Percent = 0;
        Stage = "Starting…";
        Sub = "";
        State = OpState.Running;
        Started?.Invoke();
    }

    private void Complete(string action)
    {
        double seconds = (DateTime.Now - _started).TotalSeconds;
        IsIndeterminate = false;
        Percent = 100;
        Stage = _sawFailure ? "Finished with errors" : "Finished";
        Sub = $"took {seconds:0} s";
        State = _sawFailure ? OpState.Failed : OpState.Done;
        Finished?.Invoke(action);
    }

    private void Fail(string action, Exception ex)
    {
        bool cancelled = Dialogs.IsCancelled(ex);
        Result(Dialogs.Describe(ex));
        IsIndeterminate = false;
        Stage = cancelled ? "Cancelled" : "Failed";
        Sub = cancelled ? "Nothing was changed." : "see the message below";
        State = cancelled ? OpState.Cancelled : OpState.Failed;
        Failed?.Invoke(action, cancelled);
    }
}
