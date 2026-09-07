using Futuros.Bot.Models;
using Skender.Stock.Indicators;

namespace Futuros.Bot.Strategies;

/// <summary>
/// Compra/vende la recuperación de la EMA rápida después de un retroceso dentro
/// de una tendencia alineada. Evita perseguir velas ya extendidas.
/// </summary>
public sealed class TrendPullbackStrategy : IStrategy
{
    private readonly int _fastPeriod;
    private readonly int _slowPeriod;
    private readonly decimal _minimumAdx;
    private readonly decimal _volumeMultiplier;

    public TrendPullbackStrategy(
        int fastPeriod = 20,
        int slowPeriod = 50,
        decimal minimumAdx = 20m,
        decimal volumeMultiplier = 0.6m)
    {
        if (fastPeriod < 5 || slowPeriod <= fastPeriod)
            throw new ArgumentOutOfRangeException(nameof(fastPeriod));
        if (minimumAdx < 0) throw new ArgumentOutOfRangeException(nameof(minimumAdx));
        if (volumeMultiplier <= 0) throw new ArgumentOutOfRangeException(nameof(volumeMultiplier));
        _fastPeriod = fastPeriod;
        _slowPeriod = slowPeriod;
        _minimumAdx = minimumAdx;
        _volumeMultiplier = volumeMultiplier;
    }

    public string Name => $"Trend Pullback {_fastPeriod}/{_slowPeriod}";
    public string Description =>
        $"Recuperación EMA{_fastPeriod} en tendencia EMA{_slowPeriod}/200 + RSI/ADX/volumen";

    public TradeSignal Evaluate(IReadOnlyList<CandleData> candles, SignalType? currentPosition)
    {
        if (candles.Count < 210)
            return NoSignal();

        var quotes = candles.Select(c => c.ToQuote()).ToList();
        var fast = quotes.GetEma(_fastPeriod).ToList();
        var slow = quotes.GetEma(_slowPeriod).ToList();
        var ema200 = quotes.GetEma(200).ToList();
        var rsi = quotes.GetRsi(14).ToList();
        var adx = quotes.GetAdx(14).ToList();
        var atr = quotes.GetAtr(14).ToList();
        var i = candles.Count - 1;
        var previous = i - 1;

        var fastNow = (decimal?)fast[i].Ema;
        var fastPrevious = (decimal?)fast[previous].Ema;
        var slowNow = (decimal?)slow[i].Ema;
        var trend = (decimal?)ema200[i].Ema;
        var rsiNow = (decimal?)rsi[i].Rsi;
        var adxNow = (decimal?)adx[i].Adx;
        var atrNow = (decimal?)atr[i].Atr;
        if (fastNow is null || fastPrevious is null || slowNow is null || trend is null ||
            rsiNow is null || adxNow is null || atrNow is null or <= 0)
            return NoSignal();

        var candle = candles[i];
        var previousCandle = candles[previous];
        var bullishTrend = fastNow > slowNow && slowNow > trend;
        var bearishTrend = fastNow < slowNow && slowNow < trend;

        if (currentPosition == SignalType.Long && (!bullishTrend || candle.Close < slowNow))
            return Signal(SignalType.CloseLong, candle, 0.70m, "Pérdida de alineación alcista");
        if (currentPosition == SignalType.Short && (!bearishTrend || candle.Close > slowNow))
            return Signal(SignalType.CloseShort, candle, 0.70m, "Pérdida de alineación bajista");
        if (currentPosition is not null || adxNow < _minimumAdx)
            return NoSignal();

        var averageVolume = candles.Skip(Math.Max(0, i - 20)).Take(Math.Min(20, i)).Average(c => c.Volume);
        var volumeConfirmed = averageVolume > 0 && candle.Volume >= averageVolume * _volumeMultiplier;
        var distanceAtr = Math.Abs(candle.Close - fastNow.Value) / atrNow.Value;
        if (!volumeConfirmed || distanceAtr > 1.25m)
            return NoSignal();

        var recoveredUp = previousCandle.Close <= fastPrevious && candle.Close > fastNow &&
            candle.Low <= fastNow && candle.Close > candle.Open;
        var recoveredDown = previousCandle.Close >= fastPrevious && candle.Close < fastNow &&
            candle.High >= fastNow && candle.Close < candle.Open;

        if (bullishTrend && recoveredUp && rsiNow is >= 48m and <= 70m)
            return Signal(
                SignalType.Long,
                candle,
                0.72m,
                $"Pullback recupera EMA{_fastPeriod} + RSI {rsiNow:F1} + ADX {adxNow:F1}");

        if (bearishTrend && recoveredDown && rsiNow is >= 30m and <= 52m)
            return Signal(
                SignalType.Short,
                candle,
                0.72m,
                $"Rally rechaza EMA{_fastPeriod} + RSI {rsiNow:F1} + ADX {adxNow:F1}");

        return NoSignal();
    }

    private TradeSignal Signal(SignalType type, CandleData candle, decimal confidence, string reason) => new()
    {
        Signal = type,
        StrategyName = Name,
        Price = candle.Close,
        Timestamp = candle.OpenTime,
        Confidence = confidence,
        Reason = reason
    };

    private static TradeSignal NoSignal() => new() { Signal = SignalType.None };
}
