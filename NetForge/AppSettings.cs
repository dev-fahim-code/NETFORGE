using System.IO;
using System.Text.Json;

namespace NETFORGE;

/// <summary>Remembers window size/position and the last choices (%LOCALAPPDATA%\NETFORGE\settings.json).</summary>
public class AppSettings
{
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool Maximized { get; set; }
    public int SelectedTab { get; set; }

    public string? DnsAdapter { get; set; }
    public string? TuneAdapter { get; set; }
    public string? MtuAdapter { get; set; }
    public string? DnsProvider { get; set; }
    public string? CustomPrimary { get; set; }
    public string? CustomSecondary { get; set; }
    public string? CustomPrimary6 { get; set; }
    public string? CustomSecondary6 { get; set; }
    public string? OverviewPingTarget { get; set; }
    public bool AutoRefresh { get; set; } = true;
    public int RefreshSeconds { get; set; } = 10;   // Overview auto-refresh interval, 2 to 3600
    public bool HideIps { get; set; }               // mask IP addresses on the Overview
    public string? ExtraDnsServers { get; set; }
    public string? PingHost { get; set; }
    public bool UseDoh { get; set; }
    public bool TestIpv6 { get; set; }
    public int KeepBackups { get; set; } = 30;
    public string Theme { get; set; } = "Dark";   // "Dark" or "Light"

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NETFORGE", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch (Exception ex) { AppLog.Error("Could not read settings: " + ex.Message); }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { AppLog.Error("Could not save settings: " + ex.Message); }
    }
}
