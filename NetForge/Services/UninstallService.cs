using System.Diagnostics;
using System.IO;
using System.Text;

namespace NETFORGE;

/// <summary>
/// Starts the clean uninstall. NETFORGE cannot delete its own EXE while it runs, so a small hidden PowerShell helper is
/// started first; it waits for NETFORGE to exit and then removes everything in the plan
/// (see <see cref="UninstallPlanner"/>). The helper script is passed on the command line (-EncodedCommand), so there is
/// no script file another program could swap before it runs.
/// </summary>
public static class UninstallService
{
    public static UninstallPlan CurrentPlan() => UninstallPlanner.Build(
        Environment.ProcessPath,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Path.GetTempPath().TrimEnd('\\', '/'));

    /// <summary>Starts the helper. Returns (true, "") when it is running; then the caller must close NETFORGE right away.</summary>
    public static (bool Ok, string Message) StartCleanup(UninstallPlan plan)
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            string script = UninstallPlanner.BuildScript(plan, self.Id, self.StartTime.ToUniversalTime().Ticks);
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            string powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(powershell))
                return (false, "Windows PowerShell was not found, so NETFORGE cannot remove itself. Nothing was changed.");

            AppLog.Info("Uninstall: starting the cleanup helper.");
            var psi = new ProcessStartInfo(powershell,
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encoded}")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var helper = Process.Start(psi);
            if (helper == null) return (false, "The cleanup helper could not be started. Nothing was changed.");
            return (true, "");
        }
        catch (Exception ex)
        {
            AppLog.Error("Uninstall: " + ex);
            return (false, "The cleanup helper could not be started: " + ex.Message + " Nothing was changed.");
        }
    }
}
