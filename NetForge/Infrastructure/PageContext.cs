namespace NETFORGE;

/// <summary>
/// What MainWindow hands to each page (DNS Manager, Game region test, Settings), so the pages never reach back into it.
/// </summary>
public sealed class PageContext
{
    /// <summary>The one shared settings object (also used by MainWindow).</summary>
    public required AppSettings Settings { get; init; }

    /// <summary>
    /// Runs work under the app-wide "one operation at a time" gate (wait cursor, log, Recent operations).
    /// The work returns true on success. The result is false when the work failed or another operation was already running.
    /// </summary>
    public required Func<string, Func<Task<bool>>, Task<bool>> RunGuarded { get; init; }

    /// <summary>Adds a line to "Recent operations" on the Overview.</summary>
    public required Action<string> AddRecent { get; init; }

    /// <summary>Asks the Overview to re-read the network (after DNS was changed).</summary>
    public required Action NetworkChanged { get; init; }
}
