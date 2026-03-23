using Futuros.Bot.Models;
using Skender.Stock.Indicators;

namespace Futuros.Bot.Strategies;

/// <summary>
/// EMA Crossover mejorado con filtro EMA200 (tendencia) + ADX (fuerza de tendencia).
/// Solo opera a favor de la tendencia y cuando hay momentum suficiente.
/// </summary>
public class EmaCrossoverStrategy : IStrategy
{
    private readonly int _fastPeriod;
    private readonly int _slowPeriod;

    public string Name => "EMA Crossover v2";
    public string Description => $"EMA({_fastPeriod}) x EMA({_slowPeriod}) + EMA200 + ADX";

    public EmaCrossoverStrategy(int fastPeriod = 13, int slowPeriod = 34)
    {
        _fastPeriod = fastPeriod;
        _slowPeriod = slowPeriod;
    }

    public TradeSignal Evaluate(IReadOnlyList<CandleData> candles, SignalType? currentPosition)
    {
        if (candles.Count < 210)
            return new TradeSignal { Signal = SignalType.None };

        var quotes = candles.Select(c => c.ToQuote()).ToList();
        var fastEma = quotes.GetEma(_fastPeriod).ToList();
        var slowEma = quotes.GetEma(_slowPeriod).ToList();
        var ema200 = quotes.GetEma(200).ToList();
        var adx = quotes.GetAdx(14).ToList();

        var current = candles.Count - 1;
        var prev = candles.Count - 2;

        var fastNow = (decimal?)fastEma[current].Ema;
        var fastPrev = (decimal?)fastEma[prev].Ema;
        var slowNow = (decimal?)slowEma[current].Ema;
        var slowPrev = (decimal?)slowEma[prev].Ema;
        var trend = (decimal?)ema200[current].Ema;
        var adxVal = (decimal?)adx[current].Adx;

        if (fastNow == null || fastPrev == null || slowNow == null || slowPrev == null ||
            trend == null || adxVal == null)
            return new TradeSignal { Signal = SignalType.None };

        var price = candles[current].Close;

        // Filtro ADX: solo operar si hay tendencia (ADX > 20)
        if (adxVal < 20)
            return new TradeSignal { Signal = SignalType.None };

        bool trendUp = price > trend;
        bool trendDown = price < trend;

        // Bullish crossover + tendencia alcista
        if (fastPrev <= slowPrev && fastNow > slowNow && trendUp)
        {
            if (currentPosition == SignalType.Short)
                return new TradeSignal
                {
                    Signal = SignalType.CloseShort,
                    StrategyName = Name,
                    Price = price,
                    Timestamp = candles[current].OpenTime,
                    Confidence = 0.75m,
                    Reason = $"EMA{_fastPeriod}>EMA{_slowPeriod} + precio>EMA200 + ADX {adxVal:F1}"
                };

            return new TradeSignal
            {
                Signal = SignalType.Long,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[current].OpenTime,
                Confidence = 0.75m,
                Reason = $"EMA{_fastPeriod}>EMA{_slowPeriod} + precio>EMA200 + ADX {adxVal:F1}"
            };
        }

        // Bearish crossover + tendencia bajista
        if (fastPrev >= slowPrev && fastNow < slowNow && trendDown)
        {
            if (currentPosition == SignalType.Long)
                return new TradeSignal
                {
                    Signal = SignalType.CloseLong,
                    StrategyName = Name,
                    Price = price,
                    Timestamp = candles[current].OpenTime,
                    Confidence = 0.75m,
                    Reason = $"EMA{_fastPeriod}<EMA{_slowPeriod} + precio<EMA200 + ADX {adxVal:F1}"
                };

            return new TradeSignal
            {
                Signal = SignalType.Short,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[current].OpenTime,
                Confidence = 0.75m,
                Reason = $"EMA{_fastPeriod}<EMA{_slowPeriod} + precio<EMA200 + ADX {adxVal:F1}"
            };
        }

        return new TradeSignal { Signal = SignalType.None };
    }
}
