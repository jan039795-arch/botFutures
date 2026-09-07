using Futuros.Bot.Models;

namespace Futuros.Bot.Strategies;

/// <summary>
/// Conserva las entradas y salidas de una estrategia probada, pero rechaza
/// entradas cuyo régimen, vela o distribución de analogías históricas se opone.
/// Nunca genera una entrada por sí misma.
/// </summary>
public sealed class CandleGateStrategy : IStrategy
{
    private readonly IStrategy _inner;
    private readonly int _horizonCandles;
    private readonly int _neighbors;
    private readonly decimal _minimumDirectionalProbability;

    public CandleGateStrategy(
        IStrategy inner,
        int horizonCandles = 12,
        int neighbors = 40,
        decimal minimumDirectionalProbability = 0.52m)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        if (horizonCandles < 1) throw new ArgumentOutOfRangeException(nameof(horizonCandles));
        if (neighbors < 10) throw new ArgumentOutOfRangeException(nameof(neighbors));
        if (minimumDirectionalProbability is < 0.50m or >= 1m)
            throw new ArgumentOutOfRangeException(nameof(minimumDirectionalProbability));

        _horizonCandles = horizonCandles;
        _neighbors = neighbors;
        _minimumDirectionalProbability = minimumDirectionalProbability;
    }

    public string Name => $"{_inner.Name} + Candle Gate";
    public string Description => $"{_inner.Description}; filtro de régimen y analogías h{_horizonCandles}";

    public TradeSignal Evaluate(IReadOnlyList<CandleData> candles, SignalType? currentPosition)
    {
        var innerSignal = _inner.Evaluate(candles, currentPosition);
        if (innerSignal.Signal is SignalType.None or SignalType.CloseLong or SignalType.CloseShort)
            return innerSignal;

        var reading = CandleMarketAnalyzer.Analyze(candles, _horizonCandles, _neighbors);
        if (!reading.HasForecast || reading.IsOverextended || reading.RelativeVolume < 0.50m)
            return NoSignal();

        var bearishProbability = 1m - reading.BullishProbability;
        var longAllowed = innerSignal.Signal == SignalType.Long &&
            reading.Regime == MarketRegime.BullishTrend &&
            reading.BullishProbability >= _minimumDirectionalProbability &&
            reading.ExpectedReturnPercent > 0 &&
            reading.Pattern is not ("Envolvente bajista" or "Rechazo superior (estrella fugaz)");
        var shortAllowed = innerSignal.Signal == SignalType.Short &&
            reading.Regime == MarketRegime.BearishTrend &&
            bearishProbability >= _minimumDirectionalProbability &&
            reading.ExpectedReturnPercent < 0 &&
            reading.Pattern is not ("Envolvente alcista" or "Rechazo inferior (martillo)");

        if (!longAllowed && !shortAllowed)
            return NoSignal();

        var probability = innerSignal.Signal == SignalType.Long
            ? reading.BullishProbability
            : bearishProbability;
        return innerSignal with
        {
            StrategyName = Name,
            Confidence = Math.Min(innerSignal.Confidence, probability),
            Reason = $"{innerSignal.Reason} | Gate: {reading.Regime}, Pdir {probability:P1}, " +
                     $"E[r] {reading.ExpectedReturnPercent:F3}%, {reading.Pattern}"
        };
    }

    private static TradeSignal NoSignal() => new() { Signal = SignalType.None };
}
