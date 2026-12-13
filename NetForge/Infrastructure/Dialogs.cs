using System.ComponentModel;
using System.Windows;

namespace NETFORGE;

/// <summary>Message boxes and error wording shared by the page view models (same text MainWindow uses).</summary>
public static class Dialogs
{
    public static bool Confirm(string message) =>
        MessageBox.Show(message, "NETFORGE confirmation", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    public static void Info(string message) => MessageBox.Show(message, "NETFORGE");

    /// <summary>True when the administrator (UAC) prompt was declined.</summary>
    public static bool IsCancelled(Exception ex) => ex is Win32Exception { NativeErrorCode: 1223 };

    public static string Describe(Exception ex) =>
        IsCancelled(ex)
            ? "Cancelled: administrator permission (UAC) was declined. Nothing was changed."
            : "ERROR: " + ex.Message;
}
