using Futuros.Bot.Models;
using Skender.Stock.Indicators;

namespace Futuros.Bot.Strategies;

/// <summary>
/// Estrategia tendencial más activa que un cruce EMA puro. Permite reentrar
/// cuando precio o RSI recuperan momentum dentro de una tendencia ya alineada.
/// Mantiene filtros de ADX, volumen y extensión por ATR para evitar perseguir
/// movimientos agotados.
/// </summary>
public sealed class ActiveTrendStrategy : IStrategy
{
    private readonly int _fastPeriod;
    private readonly int _slowPeriod;
    private readonly decimal _minimumAdx;
    private readonly decimal _volumeMultiplier;
    private readonly decimal _momentumBand;
    private readonly decimal _maximumAtrExtension;

    public ActiveTrendStrategy(
        int fastPeriod = 13,
        int slowPeriod = 34,
        decimal minimumAdx = 16m,
        decimal volumeMultiplier = 0.5m,
        decimal momentumBand = 2m,
        decimal maximumAtrExtension = 1.5m)
    {
        if (fastPeriod < 5 || slowPeriod <= fastPeriod)
            throw new ArgumentOutOfRangeException(nameof(fastPeriod));
        if (minimumAdx < 0) throw new ArgumentOutOfRangeException(nameof(minimumAdx));
        if (volumeMultiplier <= 0) throw new ArgumentOutOfRangeException(nameof(volumeMultiplier));
        if (momentumBand is < 0m or > 7m)
            throw new ArgumentOutOfRangeException(nameof(momentumBand));
        if (maximumAtrExtension <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumAtrExtension));

        _fastPeriod = fastPeriod;
        _slowPeriod = slowPeriod;
        _minimumAdx = minimumAdx;
        _volumeMultiplier = volumeMultiplier;
        _momentumBand = momentumBand;
        _maximumAtrExtension = maximumAtrExtension;
    }

    public string Name =>
        $"Active Trend {_fastPeriod}/{_slowPeriod} A{_minimumAdx:0} V{_volumeMultiplier:0.0} B{_momentumBand:0}";

    public string Description =>
        $"EMA {_fastPeriod}/{_slowPeriod}/200 + recuperación RSI/precio + ADX/volumen/ATR";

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
        var slowPrevious = (decimal?)slow[previous].Ema;
        var trendNow = (decimal?)ema200[i].Ema;
        var trendPrevious = (decimal?)ema200[previous].Ema;
        var rsiNow = (decimal?)rsi[i].Rsi;
        var rsiPrevious = (decimal?)rsi[previous].Rsi;
        var adxNow = (decimal?)adx[i].Adx;
        var adxPrevious = (decimal?)adx[previous].Adx;
        var positiveDi = (decimal?)adx[i].Pdi;
        var negativeDi = (decimal?)adx[i].Mdi;
        var atrNow = (decimal?)atr[i].Atr;

        if (fastNow is null || fastPrevious is null || slowNow is null || slowPrevious is null ||
            trendNow is null || trendPrevious is null || rsiNow is null || rsiPrevious is null ||
            adxNow is null || adxPrevious is null || positiveDi is null || negativeDi is null ||
            atrNow is null or <= 0)
            return NoSignal();

        var candle = candles[i];
        var previousCandle = candles[previous];
        var bullishAlignment = fastNow > slowNow && slowNow > trendNow;
        var bearishAlignment = fastNow < slowNow && slowNow < trendNow;
        var bullishTrend = bullishAlignment && fastNow >= fastPrevious &&
            slowNow >= slowPrevious && trendNow >= trendPrevious && positiveDi > negativeDi;
        var bearishTrend = bearishAlignment && fastNow <= fastPrevious &&
            slowNow <= slowPrevious && trendNow <= trendPrevious && negativeDi > positiveDi;

        // Salidas de señal: el motor conserva además stop, take-profit y trailing.
        if (currentPosition == SignalType.Long &&
            (!bullishAlignment || (candle.Close < slowNow && rsiNow < 42m)))
        {
            return Signal(SignalType.CloseLong, candle, 0.68m,
                $"Momentum alcista perdido: RSI {rsiNow:F1}");
        }

        if (currentPosition == SignalType.Short &&
            (!bearishAlignment || (candle.Close > slowNow && rsiNow > 58m)))
        {
            return Signal(SignalType.CloseShort, candle, 0.68m,
                $"Momentum bajista perdido: RSI {rsiNow:F1}");
        }

        // ADX puede ceder ligeramente, pero no debe estar colapsando.
        if (currentPosition is not null || adxNow < _minimumAdx || adxNow < adxPrevious * 0.97m)
            return NoSignal();

        var volumeWindow = candles.Skip(i - 20).Take(20).ToList();
        var averageVolume = volumeWindow.Average(c => c.Volume);
        var volumeConfirmed = averageVolume > 0 && candle.Volume >= averageVolume * _volumeMultiplier;
        if (!volumeConfirmed)
            return NoSignal();

        var distanceFromFastAtr = Math.Abs(candle.Close - fastNow.Value) / atrNow.Value;
        if (distanceFromFastAtr > _maximumAtrExtension)
            return NoSignal();

        var recoveredFastUp = previousCandle.Close <= fastPrevious && candle.Close > fastNow;
        var recoveredFastDown = previousCandle.Close >= fastPrevious && candle.Close < fastNow;
        var longMomentumLevel = 50m + _momentumBand;
        var shortMomentumLevel = 50m - _momentumBand;
        var recoveredMomentumUp = rsiPrevious <= longMomentumLevel && rsiNow > longMomentumLevel;
        var recoveredMomentumDown = rsiPrevious >= shortMomentumLevel && rsiNow < shortMomentumLevel;
        var bullishCandle = candle.Close > candle.Open;
        var bearishCandle = candle.Close < candle.Open;
        var candleRange = Math.Max(candle.High - candle.Low, candle.Close * 0.000001m);
        var bodyRatio = Math.Abs(candle.Close - candle.Open) / candleRange;
        var closeLocation = (candle.Close - candle.Low) / candleRange;

        if (bullishTrend && candle.Close > fastNow && bullishCandle && bodyRatio >= 0.20m &&
            closeLocation >= 0.60m && (recoveredFastUp || recoveredMomentumUp) &&
            rsiNow <= 70m)
        {
            var trigger = recoveredFastUp ? $"recupera EMA{_fastPeriod}" : "RSI recupera momentum";
            return Signal(
                SignalType.Long,
                candle,
                Confidence(adxNow.Value),
                $"{trigger} + ADX {adxNow:F1} + RSI {rsiNow:F1}");
        }

        if (bearishTrend && candle.Close < fastNow && bearishCandle && bodyRatio >= 0.20m &&
            closeLocation <= 0.40m && (recoveredFastDown || recoveredMomentumDown) &&
            rsiNow >= 30m)
        {
            var trigger = recoveredFastDown ? $"rechaza EMA{_fastPeriod}" : "RSI pierde momentum";
            return Signal(
                SignalType.Short,
                candle,
                Confidence(adxNow.Value),
                $"{trigger} + ADX {adxNow:F1} + RSI {rsiNow:F1}");
        }

        return NoSignal();
    }

    private decimal Confidence(decimal adx) =>
        Math.Clamp(0.62m + (adx - _minimumAdx) / 100m, 0.62m, 0.85m);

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
