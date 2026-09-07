using Futuros.Bot.Models;
using Skender.Stock.Indicators;

namespace Futuros.Bot.Strategies;

/// <summary>
/// Ruptura de canal Donchian confirmada por tendencia mayor, ADX, volumen y
/// cierre cerca del extremo de la vela. El canal siempre excluye la vela actual.
/// </summary>
public sealed class DonchianBreakoutStrategy : IStrategy
{
    private readonly int _entryPeriod;
    private readonly int _exitPeriod;
    private readonly decimal _minimumAdx;
    private readonly decimal _volumeMultiplier;

    public DonchianBreakoutStrategy(
        int entryPeriod = 20,
        int exitPeriod = 10,
        decimal minimumAdx = 20m,
        decimal volumeMultiplier = 0.8m)
    {
        if (entryPeriod < 10) throw new ArgumentOutOfRangeException(nameof(entryPeriod));
        if (exitPeriod < 3 || exitPeriod >= entryPeriod)
            throw new ArgumentOutOfRangeException(nameof(exitPeriod));
        if (minimumAdx < 0) throw new ArgumentOutOfRangeException(nameof(minimumAdx));
        if (volumeMultiplier <= 0) throw new ArgumentOutOfRangeException(nameof(volumeMultiplier));

        _entryPeriod = entryPeriod;
        _exitPeriod = exitPeriod;
        _minimumAdx = minimumAdx;
        _volumeMultiplier = volumeMultiplier;
    }

    public string Name => $"Donchian Breakout {_entryPeriod}/{_exitPeriod}";
    public string Description =>
        $"Canal Donchian {_entryPeriod}, salida {_exitPeriod}, EMA200, ADX>={_minimumAdx}, volumen";

    public TradeSignal Evaluate(IReadOnlyList<CandleData> candles, SignalType? currentPosition)
    {
        if (candles.Count < 210 || candles.Count <= _entryPeriod + 2)
            return NoSignal();

        var quotes = candles.Select(c => c.ToQuote()).ToList();
        var ema200 = quotes.GetEma(200).ToList();
        var adx = quotes.GetAdx(14).ToList();
        var atr = quotes.GetAtr(14).ToList();
        var i = candles.Count - 1;
        var trend = (decimal?)ema200[i].Ema;
        var adxValue = (decimal?)adx[i].Adx;
        var atrValue = (decimal?)atr[i].Atr;
        if (trend is null || adxValue is null || atrValue is null or <= 0)
            return NoSignal();

        var candle = candles[i];
        var entryStart = i - _entryPeriod;
        var channelHigh = candles.Skip(entryStart).Take(_entryPeriod).Max(c => c.High);
        var channelLow = candles.Skip(entryStart).Take(_entryPeriod).Min(c => c.Low);
        var exitStart = i - _exitPeriod;
        var exitHigh = candles.Skip(exitStart).Take(_exitPeriod).Max(c => c.High);
        var exitLow = candles.Skip(exitStart).Take(_exitPeriod).Min(c => c.Low);
        var exitMiddle = (exitHigh + exitLow) / 2m;

        if (currentPosition == SignalType.Long && candle.Close < exitMiddle)
            return Signal(SignalType.CloseLong, candle, 0.65m, $"Cierre bajo mitad Donchian {exitMiddle:F4}");
        if (currentPosition == SignalType.Short && candle.Close > exitMiddle)
            return Signal(SignalType.CloseShort, candle, 0.65m, $"Cierre sobre mitad Donchian {exitMiddle:F4}");
        if (currentPosition is not null)
            return NoSignal();

        var range = Math.Max(candle.High - candle.Low, candle.Close * 0.000001m);
        var closeLocation = (candle.Close - candle.Low) / range;
        var bodyRatio = Math.Abs(candle.Close - candle.Open) / range;
        var averageVolume = candles.Skip(Math.Max(0, i - 20)).Take(Math.Min(20, i)).Average(c => c.Volume);
        var volumeConfirmed = averageVolume > 0 && candle.Volume >= averageVolume * _volumeMultiplier;
        var volatilityPercent = atrValue.Value / candle.Close * 100m;
        var trendStrength = adxValue.Value >= _minimumAdx;

        if (candle.Close > channelHigh && candle.Close > trend.Value && trendStrength &&
            volumeConfirmed && closeLocation >= 0.65m && bodyRatio >= 0.35m)
        {
            return Signal(
                SignalType.Long,
                candle,
                Math.Clamp(0.60m + (adxValue.Value - _minimumAdx) / 100m, 0.60m, 0.90m),
                $"Ruptura {channelHigh:F4} + EMA200 + ADX {adxValue:F1} + ATR {volatilityPercent:F2}%");
        }

        if (candle.Close < channelLow && candle.Close < trend.Value && trendStrength &&
            volumeConfirmed && closeLocation <= 0.35m && bodyRatio >= 0.35m)
        {
            return Signal(
                SignalType.Short,
                candle,
                Math.Clamp(0.60m + (adxValue.Value - _minimumAdx) / 100m, 0.60m, 0.90m),
                $"Ruptura {channelLow:F4} + EMA200 + ADX {adxValue:F1} + ATR {volatilityPercent:F2}%");
        }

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
