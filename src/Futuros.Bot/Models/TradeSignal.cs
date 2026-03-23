namespace Futuros.Bot.Models;

public enum SignalType
{
    None,
    Long,
    Short,
    CloseLong,
    CloseShort
}

public record TradeSignal
{
    public SignalType Signal { get; init; }
    public string StrategyName { get; init; } = string.Empty;
    public decimal Price { get; init; }
    public DateTime Timestamp { get; init; }
    public decimal Confidence { get; init; } // 0-1
    public string Reason { get; init; } = string.Empty;
}
