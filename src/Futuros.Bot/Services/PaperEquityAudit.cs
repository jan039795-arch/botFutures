using System.Text.Json;

namespace Futuros.Bot.Services;

internal sealed record PaperEquityAudit
{
    public string Version { get; init; } = PaperExecution.Version;
    public DateTime StartTime { get; init; }
    public DateTime LastValidSnapshot { get; init; }
    public decimal StartBalance { get; init; }
    public decimal Balance { get; init; }
    public decimal Equity { get; init; }
    public decimal PeakEquity { get; init; }
    public decimal MaxDrawdown { get; init; }

    // Only called once ALL open positions have valid current quotes. The old
    // drawdown is preserved in the original state; this is a new audited epoch.
    public static PaperEquityAudit Record(decimal balance, decimal equity)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "data", "equity-audit-r2.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var old = File.Exists(path) ? JsonSerializer.Deserialize<PaperEquityAudit>(File.ReadAllText(path))
            ?? throw new InvalidOperationException("Auditoría de equity ilegible.") : null;
        var peak = Math.Max(old?.PeakEquity ?? equity, equity);
        var baselinePath = Path.Combine(AppContext.BaseDirectory, "data", "deployment-baseline-r2.json");
        using var baseline = File.Exists(baselinePath) ? JsonDocument.Parse(File.ReadAllText(baselinePath)) : null;
        var state = new PaperEquityAudit { StartTime = old?.StartTime ?? DateTime.UtcNow,
            LastValidSnapshot = DateTime.UtcNow, StartBalance = old?.StartBalance ?? baseline?.RootElement.GetProperty("Balance").GetDecimal() ?? balance,
            Balance = balance, Equity = equity, PeakEquity = peak,
            MaxDrawdown = Math.Max(old?.MaxDrawdown ?? 0, peak > 0 ? (peak - equity) / peak * 100m : 0) };
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, true);
        return state;
    }
}
