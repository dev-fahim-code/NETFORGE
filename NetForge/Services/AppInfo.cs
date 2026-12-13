using System.IO;

namespace NETFORGE;

/// <summary>Version and well-known folders of NETFORGE in one place.</summary>
public static class AppInfo
{
    /// <summary>The version from NETFORGE.csproj (&lt;Version&gt;), for example "1.3.0".</summary>
    public static string Version =>
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>%LOCALAPPDATA%\NETFORGE: settings, backups and logs.</summary>
    public static string DataDir => Path.Combine(LocalAppData, "NETFORGE");

    public static string SettingsFile => Path.Combine(DataDir, "settings.json");

    /// <summary>%LOCALAPPDATA%\Programs\NETFORGE: where install.ps1 puts the program.</summary>
    public static string InstallDir => Path.Combine(LocalAppData, "Programs", "NETFORGE");
}
