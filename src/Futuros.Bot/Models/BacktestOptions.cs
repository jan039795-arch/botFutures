namespace Futuros.Bot.Models;

/// <summary>
/// Parámetros reproducibles del simulador. Los porcentajes de SL/TP/trailing
/// representan retorno sobre el margen después de aplicar apalancamiento.
/// Las comisiones y slippage son porcentajes por lado sobre el nocional.
/// </summary>
public sealed record BacktestOptions
{
    public decimal InitialBalance { get; init; } = 1_000m;
    public decimal StopLossPercent { get; init; } = 8m;
    public decimal TakeProfitPercent { get; init; } = 15m;
    public decimal TrailingStopPercent { get; init; } = 4m;
    public decimal TrailingActivationPercent { get; init; } = 8m;
    public int Leverage { get; init; } = 10;
    public decimal FeePercentPerSide { get; init; } = 0.04m;
    public decimal SlippagePercentPerSide { get; init; } = 0.03m;
    public decimal RiskPerTradePercent { get; init; } = 1m;
    public decimal MaxPositionMarginPercent { get; init; } = 25m;
    public int WarmupCandles { get; init; } = 210;
    public int IndicatorLookbackCandles { get; init; } = 600;
    public int MinimumTrades { get; init; } = 5;
    public DateTime? StartTradingAt { get; init; }
    public DateTime? StopTradingAt { get; init; }

    public BacktestOptions Validate()
    {
        if (InitialBalance <= 0) throw new ArgumentOutOfRangeException(nameof(InitialBalance));
        if (StopLossPercent <= 0) throw new ArgumentOutOfRangeException(nameof(StopLossPercent));
        if (TakeProfitPercent <= 0) throw new ArgumentOutOfRangeException(nameof(TakeProfitPercent));
        if (Leverage is < 1 or > 125) throw new ArgumentOutOfRangeException(nameof(Leverage));
        if (FeePercentPerSide < 0) throw new ArgumentOutOfRangeException(nameof(FeePercentPerSide));
        if (SlippagePercentPerSide < 0) throw new ArgumentOutOfRangeException(nameof(SlippagePercentPerSide));
        if (RiskPerTradePercent is <= 0 or > 100) throw new ArgumentOutOfRangeException(nameof(RiskPerTradePercent));
        if (MaxPositionMarginPercent is <= 0 or > 100) throw new ArgumentOutOfRangeException(nameof(MaxPositionMarginPercent));
        if (WarmupCandles < 2) throw new ArgumentOutOfRangeException(nameof(WarmupCandles));
        if (IndicatorLookbackCandles < WarmupCandles) throw new ArgumentOutOfRangeException(nameof(IndicatorLookbackCandles));
        if (MinimumTrades < 1) throw new ArgumentOutOfRangeException(nameof(MinimumTrades));
        return this;
    }
}
