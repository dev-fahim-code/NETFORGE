using System.IO;
using Microsoft.Win32;

namespace NETFORGE;

/// <summary>
/// The "Uninstall NETFORGE" window. Step 1 offers to export the restore points and settings (or to skip that on purpose);
/// step 2 removes everything. Uninstall stays disabled until the person has exported a backup or ticked "no backup needed".
/// </summary>
public sealed class UninstallViewModel : ObservableObject
{
    private string? _exportedTo;
    private bool _skipBackup;
    private bool _busy;
    private string _status = "";
    private bool _statusIsError;

    public UninstallViewModel()
    {
        var plan = UninstallService.CurrentPlan();
        Plan = plan;

        var count = BackupExporter.Count();
        BackupSummary = count.Files == 0
            ? "No restore points or settings were found, so there is nothing to export."
            : $"{count.Files} file(s), {BackupExporter.FormatSize(count.Bytes)}: your restore points and settings.";
        HasBackups = count.Files > 0;
        _skipBackup = !HasBackups;   // nothing to keep, so nothing to ask for

        RemovedList = string.Join(Environment.NewLine, plan.Folders.Select(f => "•  " + f)
            .Concat(plan.Files.Where(f => !f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)).Select(f => "•  " + f))
            .Concat(new[] { "•  Start menu and Desktop shortcuts named NETFORGE" }));

        ExportCommand = new RelayCommand(ExportAsync, () => HasBackups && !_busy);
        UninstallCommand = new RelayCommand(UninstallAsync, () => CanUninstall && !_busy);
        CancelCommand = new RelayCommand(() => CloseRequested?.Invoke(false), () => !_busy);
    }

    /// <summary>The window closes itself with this result (true = the cleanup helper is running).</summary>
    public event Action<bool>? CloseRequested;

    public UninstallPlan Plan { get; }
    public bool HasBackups { get; }
    public string BackupSummary { get; }
    public string RemovedList { get; }

    public RelayCommand ExportCommand { get; }
    public RelayCommand UninstallCommand { get; }
    public RelayCommand CancelCommand { get; }

    public string? ExportedTo
    {
        get => _exportedTo;
        private set
        {
            if (!Set(ref _exportedTo, value)) return;
            OnPropertyChanged(nameof(IsExported));
            OnPropertyChanged(nameof(CanUninstall));
        }
    }

    public bool IsExported => _exportedTo != null;

    public bool SkipBackup
    {
        get => _skipBackup;
        set
        {
            if (!Set(ref _skipBackup, value)) return;
            OnPropertyChanged(nameof(CanUninstall));
        }
    }

    /// <summary>Uninstall is allowed once a backup was exported, or the person said they do not need one.</summary>
    public bool CanUninstall => IsExported || _skipBackup;

    public string Status { get => _status; private set => Set(ref _status, value); }
    public bool StatusIsError { get => _statusIsError; private set => Set(ref _statusIsError, value); }

    private async Task ExportAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export NETFORGE backups and settings",
            Filter = "Zip archive (*.zip)|*.zip",
            FileName = BackupExporter.SuggestedName(),
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            AddExtension = true,
            DefaultExt = ".zip"
        };
        if (dialog.ShowDialog() != true) return;

        string path = dialog.FileName;
        // A backup saved inside a folder that is about to be deleted would be deleted with it.
        string? where = Plan.Folders.FirstOrDefault(f => UninstallPlanner.IsInside(path, f));
        if (where != null)
        {
            Status = "That location is removed by the uninstall. Choose another folder, for example Documents or a USB drive.";
            StatusIsError = true;
            return;
        }

        _busy = true;
        Status = "Exporting…";
        StatusIsError = false;
        try
        {
            var result = await Task.Run(() => BackupExporter.Export(path));
            ExportedTo = path;
            Status = $"Backup saved: {path}  ({result.Files} file(s), {BackupExporter.FormatSize(result.Bytes)})";
            AppLog.Info("Exported backups before uninstall to " + path);
        }
        catch (Exception ex)
        {
            ExportedTo = null;
            Status = "The backup could not be saved: " + ex.Message;
            StatusIsError = true;
            AppLog.Error("Export before uninstall: " + ex.Message);
        }
        finally { _busy = false; }
    }

    private async Task UninstallAsync()
    {
        if (!CanUninstall) return;
        string backupLine = _exportedTo != null
            ? "Your backup was saved to:\n" + _exportedTo + "\n\n"
            : "You chose not to keep a backup.\n\n";
        if (!Dialogs.Confirm(backupLine + "NETFORGE will close now and remove itself from this PC. This cannot be undone.\n\nContinue?")) return;

        _busy = true;
        Status = "Starting the cleanup…";
        StatusIsError = false;
        try
        {
            AppLog.Info("Uninstall confirmed by the user.");
            var (ok, message) = await Task.Run(() => UninstallService.StartCleanup(Plan));
            if (!ok)
            {
                Status = message;
                StatusIsError = true;
                return;
            }
            CloseRequested?.Invoke(true);
        }
        finally { _busy = false; }
    }
}
