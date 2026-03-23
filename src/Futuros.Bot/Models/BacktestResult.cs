namespace Futuros.Bot.Models;

public record TradeRecord
{
    public DateTime EntryTime { get; init; }
    public DateTime ExitTime { get; init; }
    public SignalType Direction { get; init; }
    public decimal EntryPrice { get; init; }
    public decimal ExitPrice { get; init; }
    public decimal PnlPercent { get; init; }
    public decimal PnlAbsolute { get; init; }
    public string ExitReason { get; init; } = string.Empty;
}

public class BacktestResult
{
    public string StrategyName { get; set; } = string.Empty;
    public List<TradeRecord> Trades { get; set; } = [];
    public decimal InitialBalance { get; set; }
    public decimal FinalBalance { get; set; }
    public decimal TotalPnlPercent => InitialBalance == 0 ? 0 : (FinalBalance - InitialBalance) / InitialBalance * 100;
    public int TotalTrades => Trades.Count;
    public int WinningTrades => Trades.Count(t => t.PnlAbsolute > 0);
    public int LosingTrades => Trades.Count(t => t.PnlAbsolute < 0);
    public decimal WinRate => TotalTrades == 0 ? 0 : (decimal)WinningTrades / TotalTrades * 100;
    public decimal MaxDrawdown { get; set; }
    public decimal SharpeRatio { get; set; }
    public decimal ProfitFactor
    {
        get
        {
            var grossProfit = Trades.Where(t => t.PnlAbsolute > 0).Sum(t => t.PnlAbsolute);
            var grossLoss = Math.Abs(Trades.Where(t => t.PnlAbsolute < 0).Sum(t => t.PnlAbsolute));
            return grossLoss == 0 ? grossProfit : grossProfit / grossLoss;
        }
    }
    public decimal AverageWin => WinningTrades == 0 ? 0 : Trades.Where(t => t.PnlAbsolute > 0).Average(t => t.PnlPercent);
    public decimal AverageLoss => LosingTrades == 0 ? 0 : Trades.Where(t => t.PnlAbsolute < 0).Average(t => t.PnlPercent);
}
