using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace NETFORGE;

public enum UpdateKind { None, Checking, UpToDate, Available, Error }

/// <summary>
/// The Settings page. Every option is applied the moment it changes and written to settings.json at once, so nothing
/// depends on closing the app normally. Reset puts every option back to its default and applies that right away.
/// MainWindow listens to the events below to apply theme / refresh interval to the live window.
/// </summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private bool _loading;

    private string _theme;
    private string _refreshText;
    private int _keepBackups;
    private string _savedNote = "";
    private string _refreshNote = "";
    private bool _refreshNoteIsError;
    private string _exportNote = "";
    private UpdateKind _updateKind = UpdateKind.None;
    private string _updateText = "";
    private string? _releaseUrl;

    public SettingsViewModel(PageContext ctx)
    {
        _settings = ctx.Settings;
        _theme = string.Equals(_settings.Theme, "Light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
        int secs = Math.Clamp(_settings.RefreshSeconds, 2, 3600);
        _refreshText = secs.ToString();
        _refreshNote = $"Auto refresh runs every {secs} s.";
        _keepBackups = KeepOptions.Contains(_settings.KeepBackups) ? _settings.KeepBackups : 30;

        OpenLogCommand = new RelayCommand(OpenLog);
        OpenBackupFolderCommand = new RelayCommand(OpenBackupFolder);
        OpenDataFolderCommand = new RelayCommand(OpenDataFolder);
        ExportCommand = new RelayCommand(ExportAsync);
        CheckUpdatesCommand = new RelayCommand(CheckUpdatesAsync);
        OpenReleaseCommand = new RelayCommand(OpenRelease, () => _releaseUrl != null);
        ResetCommand = new RelayCommand(Reset);
        UninstallCommand = new RelayCommand(Uninstall);
    }

    // ---- events MainWindow reacts to
    public event Action<bool>? ThemeChanged;          // true = dark
    public event Action<int>? RefreshIntervalChanged;
    public event Action? SettingsReset;                // after "Reset to defaults": MainWindow re-applies the live window
    public event Action? UninstallStarted;             // the helper is running; the app is about to close

    public IReadOnlyList<string> Themes { get; } = new[] { "Dark", "Light" };
    public IReadOnlyList<int> KeepOptions { get; } = new[] { 10, 30, 50, 100 };

    public RelayCommand OpenLogCommand { get; }
    public RelayCommand OpenBackupFolderCommand { get; }
    public RelayCommand OpenDataFolderCommand { get; }
    public RelayCommand ExportCommand { get; }
    public RelayCommand CheckUpdatesCommand { get; }
    public RelayCommand OpenReleaseCommand { get; }
    public RelayCommand ResetCommand { get; }
    public RelayCommand UninstallCommand { get; }

    public string VersionText => "NETFORGE " + AppInfo.Version;

    public string AboutText =>
        "NETFORGE " + AppInfo.Version + ". It does not run in the background and has no tray icon, startup task, service or telemetry. " +
        "Closing the window exits the app. The only web request it ever makes is the one you start with “Check for updates”. " +
        "DNS can change how fast names are looked up, but it does not directly lower game-server ping.";

    // ------------------------------------------------------------------ appearance

    public string Theme
    {
        get => _theme;
        set
        {
            if (!Set(ref _theme, value) || _loading) return;
            _settings.Theme = value;
            Persist();
            ThemeChanged?.Invoke(value == "Dark");
        }
    }

    // ------------------------------------------------------------------ overview refresh

    /// <summary>The text box content. It is checked when you leave the box or press Enter.</summary>
    public string RefreshSecondsText
    {
        get => _refreshText;
        set
        {
            Set(ref _refreshText, value ?? "");
            ApplyRefreshSeconds();
        }
    }

    public string RefreshNote { get => _refreshNote; private set => Set(ref _refreshNote, value); }
    public bool RefreshNoteIsError { get => _refreshNoteIsError; private set => Set(ref _refreshNoteIsError, value); }

    private void ApplyRefreshSeconds()
    {
        if (_loading) return;
        if (!int.TryParse(_refreshText.Trim(), out int secs) || secs < 2 || secs > 3600)
        {
            RefreshNote = "Enter a whole number from 2 to 3600.";
            RefreshNoteIsError = true;
            return;
        }
        RefreshNote = $"Auto refresh runs every {secs} s.";
        RefreshNoteIsError = false;
        if (secs == _settings.RefreshSeconds) return;
        _settings.RefreshSeconds = secs;
        Persist();
        RefreshIntervalChanged?.Invoke(secs);
    }

    // ------------------------------------------------------------------ backups and data

    public int KeepBackups
    {
        get => _keepBackups;
        set
        {
            if (!Set(ref _keepBackups, value) || _loading) return;
            _settings.KeepBackups = value;
            Persist();
        }
    }

    public string ExportNote { get => _exportNote; private set => Set(ref _exportNote, value); }

    private void OpenLog()
    {
        try
        {
            if (!File.Exists(AppLog.LogFile)) AppLog.Info("Log opened.");
            Process.Start(new ProcessStartInfo(AppLog.LogFile) { UseShellExecute = true });
        }
        catch (Exception ex) { Dialogs.Info("Could not open the log: " + ex.Message); }
    }

    private void OpenBackupFolder()
    {
        try
        {
            Directory.CreateDirectory(NetOps.BackupDir);
            Process.Start(new ProcessStartInfo(NetOps.BackupDir) { UseShellExecute = true });
        }
        catch (Exception ex) { Dialogs.Info("Could not open the backup folder: " + ex.Message); }
    }

    private void OpenDataFolder()
    {
        try
        {
            Directory.CreateDirectory(AppInfo.DataDir);
            Process.Start(new ProcessStartInfo(AppInfo.DataDir) { UseShellExecute = true });
        }
        catch (Exception ex) { Dialogs.Info("Could not open the data folder: " + ex.Message); }
    }

    private async Task ExportAsync()
    {
        var count = BackupExporter.Count();
        if (count.Files == 0) { ExportNote = "There is nothing to export yet. Backups appear after your first change."; return; }

        var dialog = new SaveFileDialog
        {
            Title = "Export NETFORGE backups and settings",
            Filter = "Zip archive (*.zip)|*.zip",
            FileName = BackupExporter.SuggestedName(),
            AddExtension = true,
            DefaultExt = ".zip"
        };
        if (dialog.ShowDialog() != true) return;

        string path = dialog.FileName;
        ExportNote = "Exporting…";
        try
        {
            var result = await Task.Run(() => BackupExporter.Export(path));
            ExportNote = $"Exported {result.Files} file(s), {BackupExporter.FormatSize(result.Bytes)}, to {path}";
            AppLog.Info("Exported backups to " + path);
        }
        catch (Exception ex)
        {
            ExportNote = "Export failed: " + ex.Message;
            AppLog.Error("Export: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ updates (only when you press the button)

    public UpdateKind UpdateState
    {
        get => _updateKind;
        private set
        {
            if (!Set(ref _updateKind, value)) return;
            OnPropertyChanged(nameof(IsChecking));
            OnPropertyChanged(nameof(HasUpdateText));
        }
    }

    public bool IsChecking => _updateKind == UpdateKind.Checking;
    public bool HasUpdateText => _updateKind != UpdateKind.None;
    public string UpdateText { get => _updateText; private set => Set(ref _updateText, value); }
    public bool CanOpenRelease => _releaseUrl != null;

    private async Task CheckUpdatesAsync()
    {
        _releaseUrl = null;
        OnPropertyChanged(nameof(CanOpenRelease));
        UpdateState = UpdateKind.Checking;
        UpdateText = "Checking GitHub for the latest release…";

        var result = await UpdateChecker.CheckAsync(AppInfo.Version);

        _releaseUrl = result.ReleaseUrl;
        OnPropertyChanged(nameof(CanOpenRelease));
        UpdateText = result.Message;
        UpdateState = result.Status switch
        {
            UpdateStatus.Available => UpdateKind.Available,
            UpdateStatus.UpToDate => UpdateKind.UpToDate,
            _ => UpdateKind.Error
        };
    }

    private void OpenRelease()
    {
        if (!UpdateChecker.IsTrustedReleaseUrl(_releaseUrl)) return;
        try { Process.Start(new ProcessStartInfo(_releaseUrl!) { UseShellExecute = true }); }
        catch (Exception ex) { Dialogs.Info("Could not open the release page: " + ex.Message); }
    }

    // ------------------------------------------------------------------ maintenance

    public string SavedNote { get => _savedNote; private set => Set(ref _savedNote, value); }

    private void Reset()
    {
        if (!Dialogs.Confirm("Reset all NETFORGE settings to their defaults?\n\n" +
                             "This resets the theme, the refresh interval, the chosen adapters, DNS options and saved custom DNS servers. " +
                             "Your backups and log are not touched.")) return;

        _settings.ResetToDefaults();
        _settings.Save();
        Reload();
        SettingsReset?.Invoke();
        SavedNote = "Settings were reset to their defaults.";
        AppLog.Info("Settings reset to defaults.");
    }

    /// <summary>Re-reads every option from the settings object (after a reset).</summary>
    private void Reload()
    {
        _loading = true;
        try
        {
            Theme = string.Equals(_settings.Theme, "Light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
            RefreshSecondsText = Math.Clamp(_settings.RefreshSeconds, 2, 3600).ToString();
            RefreshNote = $"Auto refresh runs every {Math.Clamp(_settings.RefreshSeconds, 2, 3600)} s.";
            RefreshNoteIsError = false;
            KeepBackups = KeepOptions.Contains(_settings.KeepBackups) ? _settings.KeepBackups : 30;
        }
        finally { _loading = false; }
    }

    private void Uninstall()
    {
        var window = new UninstallWindow { Owner = Application.Current.MainWindow };
        if (window.ShowDialog() != true) return;

        UninstallStarted?.Invoke();
        Application.Current.Shutdown();
    }

    private void Persist()
    {
        _settings.Save();
        SavedNote = $"Saved {DateTime.Now:HH:mm:ss}";
    }
}
