using Futuros.Bot.Models;

namespace Futuros.Bot.Strategies;

/// <summary>
/// Estrategia de régimen y analogías de velas. Sólo entra cuando una tendencia
/// fuerte, la vela actual y el comportamiento de vecinos históricos coinciden.
/// Las probabilidades son estimaciones empíricas, no garantías de resultado.
/// </summary>
public sealed class RegimeAnalogStrategy : IStrategy
{
    private readonly int _horizonCandles;
    private readonly int _neighbors;
    private readonly decimal _minimumProbability;
    private readonly decimal _minimumExpectedMovePercent;

    public RegimeAnalogStrategy(
        int horizonCandles = 12,
        int neighbors = 40,
        decimal minimumProbability = 0.60m,
        decimal minimumExpectedMovePercent = 0.20m)
    {
        if (horizonCandles < 1) throw new ArgumentOutOfRangeException(nameof(horizonCandles));
        if (neighbors < 10) throw new ArgumentOutOfRangeException(nameof(neighbors));
        if (minimumProbability is <= 0.50m or >= 1m)
            throw new ArgumentOutOfRangeException(nameof(minimumProbability));
        if (minimumExpectedMovePercent <= 0)
            throw new ArgumentOutOfRangeException(nameof(minimumExpectedMovePercent));

        _horizonCandles = horizonCandles;
        _neighbors = neighbors;
        _minimumProbability = minimumProbability;
        _minimumExpectedMovePercent = minimumExpectedMovePercent;
    }

    public string Name => $"Regime + Candle Analog h{_horizonCandles}";
    public string Description =>
        $"EMA(20/50/200) + ADX + anatomía/volumen + {_neighbors} analogías históricas";

    public TradeSignal Evaluate(IReadOnlyList<CandleData> candles, SignalType? currentPosition)
    {
        if (candles.Count < 230)
            return NoSignal();

        var reading = CandleMarketAnalyzer.Analyze(candles, _horizonCandles, _neighbors);
        if (!reading.HasForecast || reading.AnalogCount < Math.Min(20, _neighbors))
            return NoSignal();

        var candle = candles[^1];
        var bearishProbability = 1m - reading.BullishProbability;
        var strongTrend = reading.Adx >= 20m;
        var adequateVolume = reading.RelativeVolume >= 0.55m;
        var bullishCandle = reading.CloseLocation >= 0.52m && reading.BodyRangeRatio > -0.20m;
        var bearishCandle = reading.CloseLocation <= 0.48m && reading.BodyRangeRatio < 0.20m;
        var bearishRejection = reading.Pattern is "Envolvente bajista" or "Rechazo superior (estrella fugaz)";
        var bullishRejection = reading.Pattern is "Envolvente alcista" or "Rechazo inferior (martillo)";

        // Cierra cuando la distribución histórica deja de apoyar la posición o
        // cambia el régimen. No abre la posición opuesta en la misma vela.
        if (currentPosition == SignalType.Long &&
            (reading.Regime == MarketRegime.BearishTrend ||
             (reading.BullishProbability <= 0.45m && reading.ExpectedReturnPercent < -0.10m)))
        {
            return CreateSignal(
                SignalType.CloseLong,
                candle,
                reading,
                $"Salida long: P(alza) {reading.BullishProbability:P1}, E[r] {reading.ExpectedReturnPercent:F3}%");
        }

        if (currentPosition == SignalType.Short &&
            (reading.Regime == MarketRegime.BullishTrend ||
             (bearishProbability <= 0.45m && reading.ExpectedReturnPercent > 0.10m)))
        {
            return CreateSignal(
                SignalType.CloseShort,
                candle,
                reading,
                $"Salida short: P(baja) {bearishProbability:P1}, E[r] {reading.ExpectedReturnPercent:F3}%");
        }

        if (currentPosition is not null || !strongTrend || !adequateVolume || reading.IsOverextended)
            return NoSignal();

        if (reading.Regime == MarketRegime.BullishTrend &&
            reading.BullishProbability >= _minimumProbability &&
            reading.ExpectedReturnPercent >= _minimumExpectedMovePercent &&
            bullishCandle && !bearishRejection)
        {
            return CreateSignal(
                SignalType.Long,
                candle,
                reading,
                $"Tendencia alcista + P(alza) {reading.BullishProbability:P1} + " +
                $"E[r] {reading.ExpectedReturnPercent:F3}% + {reading.Pattern}");
        }

        if (reading.Regime == MarketRegime.BearishTrend &&
            bearishProbability >= _minimumProbability &&
            reading.ExpectedReturnPercent <= -_minimumExpectedMovePercent &&
            bearishCandle && !bullishRejection)
        {
            return CreateSignal(
                SignalType.Short,
                candle,
                reading,
                $"Tendencia bajista + P(baja) {bearishProbability:P1} + " +
                $"E[r] {reading.ExpectedReturnPercent:F3}% + {reading.Pattern}");
        }

        return NoSignal();
    }

    private TradeSignal CreateSignal(
        SignalType signal,
        CandleData candle,
        CandleMarketReading reading,
        string reason) => new()
    {
        Signal = signal,
        StrategyName = Name,
        Price = candle.Close,
        Timestamp = candle.OpenTime,
        Confidence = Math.Clamp(
            signal is SignalType.Short or SignalType.CloseShort
                ? 1m - reading.BullishProbability
                : reading.BullishProbability,
            0m,
            1m),
        Reason = reason
    };

    private static TradeSignal NoSignal() => new() { Signal = SignalType.None };
}
