namespace NETFORGE;

/// <summary>The "Game region diagnostic" card on the Diagnostics page (moved out of MainWindow, now with a progress display).</summary>
public sealed class RegionTestViewModel : ObservableObject
{
    public RegionTestViewModel(PageContext ctx)
    {
        Operation = new OperationViewModel(ctx.RunGuarded, "regions");
        RunCommand = new RelayCommand(RunAsync);
    }

    public OperationViewModel Operation { get; }
    public RelayCommand RunCommand { get; }

    /// <summary>The last ranking as plain lines, kept for the health report.</summary>
    public IReadOnlyList<string> LastRankLines { get; private set; } = Array.Empty<string>();

    private Task RunAsync() => Operation.RunAsync("Game region test", async () =>
    {
        Operation.Detail("Measuring the delay to data centers around the world (about 30-60 seconds).");
        var results = await NetOps.TestRegionsAsync(
            Operation.Detail,
            progress: (done, total, name) =>
                Operation.Report(done, total, name.Length > 0 ? "Testing " + name : "Ranking the results"));

        var ranked = results
            .OrderBy(r => r.Ok == 0)
            .ThenBy(r => r.MedianMs)
            .ToList();
        LastRankLines = ranked.Select((r, i) => RankLine(i, r)).ToList();   // kept for the health report

        Operation.Result("@@HEAD|GAME REGION RANKING · lowest delay first");
        Operation.Result("Legend: ★ closest · green = under 80 ms · amber = under 150 ms · red = slow or unreachable");
        double bestMs = ranked.Where(r => r.Ok > 0).Select(r => r.MedianMs).DefaultIfEmpty(1).Min();
        for (int i = 0; i < ranked.Count; i++)
        {
            var r = ranked[i];
            string state = r.Ok == 0 ? "bad" : r.MedianMs <= 80 ? "ok" : r.MedianMs <= 150 ? "warn" : "bad";
            int score = r.Ok == 0 ? 0 : (int)Math.Clamp(bestMs / r.MedianMs * 100, 5, 100);
            string median = r.Ok > 0 ? $"{r.MedianMs:0} ms" : "no reply";
            string best = r.Ok > 0 ? $"best {r.MinMs:0} ms" : "unreachable";
            Operation.Result($"@@ROW|{i + 1}|{r.Name}|{median}|{best} · passed {r.Ok}/{r.Tries}|{score}|{state}");
        }

        var top = ranked.FirstOrDefault(r => r.Ok > 0);
        Operation.Result("");
        if (top == null)
            Operation.Result("No region answered. Check your internet connection, firewall or VPN, then try again.");
        else
        {
            Operation.Result($"Closest region: {top.Name} ({top.MedianMs:0} ms).");
            var next = ranked.Skip(1).FirstOrDefault(r => r.Ok > 0);
            if (next != null) Operation.Result($"Runner-up: {next.Name} ({next.MedianMs:0} ms).");
        }
        Operation.Result("");
        Operation.Result("Note: these are cloud data centers (AWS regions), a guide to distance and routing quality. " +
                         "They are not your game's own servers, so use them to compare regions and spot a bad route, not as your exact in-game ping.");
    });

    private static string RankLine(int index, RegionResult r)
    {
        string median = r.Ok > 0 ? $"{r.MedianMs:0} ms" : "no reply";
        return $"{index + 1,2}  {r.Name,-24} {median,-9} passed {r.Ok}/{r.Tries}";
    }
}
