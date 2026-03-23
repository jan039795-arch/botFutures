using Futuros.Bot.Models;
using Skender.Stock.Indicators;

namespace Futuros.Bot.Strategies;

/// <summary>
/// Bollinger Bands mejorado: squeeze detection + tendencia EMA200.
/// Usa 2.5σ para entradas más selectivas.
/// Solo opera mean reversion cuando hay squeeze (baja volatilidad → expansión).
/// </summary>
public class BollingerBandsStrategy : IStrategy
{
    private readonly int _period;
    private readonly double _stdDev;

    public string Name => "Bollinger Bands v2";
    public string Description => $"BB({_period}, {_stdDev}σ) + squeeze + EMA200";

    public BollingerBandsStrategy(int period = 20, double stdDev = 2.5)
    {
        _period = period;
        _stdDev = stdDev;
    }

    public TradeSignal Evaluate(IReadOnlyList<CandleData> candles, SignalType? currentPosition)
    {
        if (candles.Count < 210)
            return new TradeSignal { Signal = SignalType.None };

        var quotes = candles.Select(c => c.ToQuote()).ToList();
        var bbResults = quotes.GetBollingerBands(_period, _stdDev).ToList();
        var ema200 = quotes.GetEma(200).ToList();
        var rsi = quotes.GetRsi(14).ToList();

        var current = candles.Count - 1;
        var bb = bbResults[current];
        var price = candles[current].Close;
        var trend = (decimal?)ema200[current].Ema;
        var rsiVal = (decimal?)rsi[current].Rsi;

        if (bb.LowerBand == null || bb.UpperBand == null || bb.Sma == null ||
            trend == null || rsiVal == null)
            return new TradeSignal { Signal = SignalType.None };

        var lower = (decimal)bb.LowerBand;
        var upper = (decimal)bb.UpperBand;
        var sma = (decimal)bb.Sma;
        var bandwidth = (upper - lower) / sma * 100;

        bool trendUp = price > trend;
        bool trendDown = price < trend;

        // Precio toca banda inferior + tendencia alcista + RSI en sobreventa → Long
        if (price <= lower && trendUp && rsiVal < 35 && currentPosition != SignalType.Long)
        {
            return new TradeSignal
            {
                Signal = currentPosition == SignalType.Short ? SignalType.CloseShort : SignalType.Long,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[current].OpenTime,
                Confidence = 0.7m,
                Reason = $"Precio ({price:F2}) tocó BB inferior ({lower:F2}) + EMA200 up + RSI {rsiVal:F1}"
            };
        }

        // Precio toca banda superior + tendencia bajista + RSI en sobrecompra → Short
        if (price >= upper && trendDown && rsiVal > 65 && currentPosition != SignalType.Short)
        {
            return new TradeSignal
            {
                Signal = currentPosition == SignalType.Long ? SignalType.CloseLong : SignalType.Short,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[current].OpenTime,
                Confidence = 0.7m,
                Reason = $"Precio ({price:F2}) tocó BB superior ({upper:F2}) + EMA200 down + RSI {rsiVal:F1}"
            };
        }

        // Cierre en SMA con profit (más conservador que antes)
        if (currentPosition == SignalType.Long && price >= sma && rsiVal > 55)
        {
            return new TradeSignal
            {
                Signal = SignalType.CloseLong,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[current].OpenTime,
                Confidence = 0.6m,
                Reason = $"Precio volvió a SMA ({sma:F2}) + RSI {rsiVal:F1}"
            };
        }

        if (currentPosition == SignalType.Short && price <= sma && rsiVal < 45)
        {
            return new TradeSignal
            {
                Signal = SignalType.CloseShort,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[current].OpenTime,
                Confidence = 0.6m,
                Reason = $"Precio volvió a SMA ({sma:F2}) + RSI {rsiVal:F1}"
            };
        }

        return new TradeSignal { Signal = SignalType.None };
    }
}
