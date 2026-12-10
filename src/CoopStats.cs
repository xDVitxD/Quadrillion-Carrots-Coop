using System.Globalization;
using System.Text;

namespace QuadrillionCarrotsCoop;

internal sealed class CoopStats
{
    private readonly Dictionary<string, (long Carrots, long Sales)> allTime = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, long> sessionBaseCarrots = new();
    private readonly Dictionary<int, long> sessionSales = new();
    private readonly long startedAt = Environment.TickCount64;
    private readonly string statsFile;
    private long nextSaveAt;

    public bool Visible { get; set; }
    public bool ShowAllTime { get; set; }

    public CoopStats()
    {
        var dir = Path.Combine(BepInEx.Paths.ConfigPath);
        statsFile = Path.Combine(dir, "QuadrillionCarrotsCoop-stats.txt");
        Load();
    }

    public void RecordSale(int playerId)
    {
        sessionSales[playerId] = sessionSales.GetValueOrDefault(playerId) + 1;
    }

    public void Tick(PresenceSession? session, long now)
    {
        if (session == null || now < nextSaveAt)
            return;
        nextSaveAt = now + 15_000;
        Save(session);
    }

    public void Toggle()
    {
        if (!Visible)
        {
            Visible = true;
            ShowAllTime = false;
        }
        else if (!ShowAllTime)
        {
            ShowAllTime = true;
        }
        else
        {
            Visible = false;
        }
    }

    public string FormatElapsed()
    {
        var span = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - startedAt));
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}h {span.Minutes:D2}m" : $"{span.Minutes}m {span.Seconds:D2}s";
    }

    public long GetSessionCarrots(int playerId, long totalCarrots)
    {
        if (!sessionBaseCarrots.TryGetValue(playerId, out var baseline))
        {
            sessionBaseCarrots[playerId] = baseline = totalCarrots;
        }
        return Math.Max(0, totalCarrots - baseline);
    }

    public long GetSessionSales(int playerId) => sessionSales.GetValueOrDefault(playerId);

    public (long Carrots, long Sales) GetAllTime(string name, long currentSessionCarrots, long currentSessionSales)
    {
        var saved = allTime.GetValueOrDefault(name);
        return (saved.Carrots + currentSessionCarrots, saved.Sales + currentSessionSales);
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(statsFile))
                return;
            foreach (var line in File.ReadAllLines(statsFile, Encoding.UTF8))
            {
                var parts = line.Split('|');
                if (parts.Length >= 3 &&
                    long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var carrots) &&
                    long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sales))
                    allTime[parts[0]] = (carrots, sales);
            }
        }
        catch { }
    }

    public void Save(PresenceSession session)
    {
        try
        {
            var merged = new Dictionary<string, (long Carrots, long Sales)>(allTime, StringComparer.OrdinalIgnoreCase);
            foreach (var (id, player) in session.Players)
            {
                var name = session.GetDisplayName(id);
                var sc = GetSessionCarrots(id, player.TotalCarrotsCollected);
                var ss = GetSessionSales(id);
                var prev = merged.GetValueOrDefault(name);
                merged[name] = (prev.Carrots + sc, prev.Sales + ss);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(statsFile)!);
            var sb = new StringBuilder();
            foreach (var (name, val) in merged)
                sb.Append(name.Replace('|', '_')).Append('|').Append(val.Carrots).Append('|').Append(val.Sales).AppendLine();
            File.WriteAllText(statsFile, sb.ToString(), Encoding.UTF8);
        }
        catch { }
    }
}
