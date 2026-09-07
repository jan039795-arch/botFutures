namespace Futuros.Bot.Models;

public sealed record EquityPoint(
    DateTime Time,
    decimal Balance,
    decimal Equity,
    decimal DrawdownPercent);

public record TradeRecord
{
    public DateTime EntryTime { get; init; }
    public DateTime ExitTime { get; init; }
    public SignalType Direction { get; init; }
    public decimal EntryPrice { get; init; }
    public decimal ExitPrice { get; init; }
    public decimal PnlPercent { get; init; }
    public decimal PnlAbsolute { get; init; }
    public decimal GrossPnlPercent { get; init; }
    public decimal CostPercent { get; init; }
    public decimal PositionMargin { get; init; }
    public decimal NotionalValue { get; init; }
    public int BarsHeld { get; init; }
    public string ExitReason { get; init; } = string.Empty;
}

public class BacktestResult
{
    public string StrategyName { get; set; } = string.Empty;
    public List<TradeRecord> Trades { get; set; } = [];
    public List<EquityPoint> EquityCurve { get; set; } = [];
    public decimal InitialBalance { get; set; }
    public decimal FinalBalance { get; set; }
    public decimal TotalPnlPercent => InitialBalance == 0 ? 0 : (FinalBalance - InitialBalance) / InitialBalance * 100;
    public int TotalTrades => Trades.Count;
    public int WinningTrades => Trades.Count(t => t.PnlAbsolute > 0);
    public int LosingTrades => Trades.Count(t => t.PnlAbsolute < 0);
    public decimal WinRate => TotalTrades == 0 ? 0 : (decimal)WinningTrades / TotalTrades * 100;
    public decimal MaxDrawdown { get; set; }
    public TimeSpan MaxDrawdownDuration { get; set; }
    public decimal SharpeRatio { get; set; }
    public decimal SortinoRatio { get; set; }
    public decimal ExposurePercent { get; set; }
    public decimal TotalCosts { get; set; }
    public decimal RankScore { get; set; }
    public decimal ProfitFactor
    {
        get
        {
            var grossProfit = Trades.Where(t => t.PnlAbsolute > 0).Sum(t => t.PnlAbsolute);
            var grossLoss = Math.Abs(Trades.Where(t => t.PnlAbsolute < 0).Sum(t => t.PnlAbsolute));
            return grossLoss == 0 ? (grossProfit > 0 ? 99 : 0) : grossProfit / grossLoss;
        }
    }
    public decimal GrossProfit => Trades.Where(t => t.PnlAbsolute > 0).Sum(t => t.PnlAbsolute);
    public decimal GrossLoss => Math.Abs(Trades.Where(t => t.PnlAbsolute < 0).Sum(t => t.PnlAbsolute));
    public decimal AverageWin => WinningTrades == 0 ? 0 : Trades.Where(t => t.PnlAbsolute > 0).Average(t => t.PnlPercent);
    public decimal AverageLoss => LosingTrades == 0 ? 0 : Trades.Where(t => t.PnlAbsolute < 0).Average(t => t.PnlPercent);
    public decimal Expectancy => TotalTrades == 0 ? 0 : Trades.Average(t => t.PnlAbsolute);
    public decimal ExpectancyPercent => TotalTrades == 0 ? 0 : Trades.Average(t => t.PnlPercent);
    public decimal AverageTrade => TotalTrades == 0 ? 0 : Trades.Average(t => t.PnlAbsolute);
    public decimal CalmarRatio => MaxDrawdown <= 0
        ? (TotalPnlPercent > 0 ? 99 : 0)
        : TotalPnlPercent / MaxDrawdown;
    public TimeSpan AverageDuration => TotalTrades == 0
        ? TimeSpan.Zero
        : TimeSpan.FromTicks((long)Trades.Average(t => (t.ExitTime - t.EntryTime).Ticks));

    public int MaxConsecutiveWins => CalculateMaxStreak(win: true);
    public int MaxConsecutiveLosses => CalculateMaxStreak(win: false);

    private int CalculateMaxStreak(bool win)
    {
        var current = 0;
        var maximum = 0;

        foreach (var trade in Trades.OrderBy(t => t.ExitTime))
        {
            var matches = win ? trade.PnlAbsolute > 0 : trade.PnlAbsolute <= 0;
            current = matches ? current + 1 : 0;
            maximum = Math.Max(maximum, current);
        }

        return maximum;
    }
}
