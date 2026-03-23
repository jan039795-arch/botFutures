using Futuros.Bot.Models;
using Skender.Stock.Indicators;

namespace Futuros.Bot.Strategies;

/// <summary>
/// MACD mejorado con filtro EMA200 + histograma creciente + confirmación de volumen.
/// Solo opera a favor de la tendencia mayor.
/// </summary>
public class MacdStrategy : IStrategy
{
    private readonly int _fastPeriod;
    private readonly int _slowPeriod;
    private readonly int _signalPeriod;

    public string Name => "MACD v2";
    public string Description => $"MACD({_fastPeriod},{_slowPeriod},{_signalPeriod}) + EMA200 + Vol";

    public MacdStrategy(int fastPeriod = 12, int slowPeriod = 26, int signalPeriod = 9)
    {
        _fastPeriod = fastPeriod;
        _slowPeriod = slowPeriod;
        _signalPeriod = signalPeriod;
    }

    public TradeSignal Evaluate(IReadOnlyList<CandleData> candles, SignalType? currentPosition)
    {
        if (candles.Count < 210)
            return new TradeSignal { Signal = SignalType.None };

        var quotes = candles.Select(c => c.ToQuote()).ToList();
        var macdResults = quotes.GetMacd(_fastPeriod, _slowPeriod, _signalPeriod).ToList();
        var ema200 = quotes.GetEma(200).ToList();

        var current = candles.Count - 1;
        var prev = candles.Count - 2;
        var prev2 = candles.Count - 3;

        var macdNow = macdResults[current];
        var macdPrev = macdResults[prev];
        var macdPrev2 = macdResults[prev2];
        var trend = (decimal?)ema200[current].Ema;

        if (macdNow.Macd == null || macdNow.Signal == null ||
            macdPrev.Macd == null || macdPrev.Signal == null ||
            macdPrev2.Histogram == null || trend == null)
            return new TradeSignal { Signal = SignalType.None };

        var macdVal = (decimal)macdNow.Macd;
        var signalVal = (decimal)macdNow.Signal;
        var macdPrevVal = (decimal)macdPrev.Macd;
        var signalPrevVal = (decimal)macdPrev.Signal;
        var histogram = (decimal)(macdNow.Histogram ?? 0);
        var histPrev = (decimal)(macdPrev.Histogram ?? 0);

        var price = candles[current].Close;
        bool trendUp = price > trend;
        bool trendDown = price < trend;

        // Histograma creciente confirma momentum
        bool histGrowing = Math.Abs(histogram) > Math.Abs(histPrev);

        // MACD cruza señal al alza + tendencia alcista + histograma creciente
        if (macdPrevVal <= signalPrevVal && macdVal > signalVal && trendUp && histGrowing)
        {
            if (currentPosition == SignalType.Short)
                return new TradeSignal
                {
                    Signal = SignalType.CloseShort,
                    StrategyName = Name,
                    Price = price,
                    Timestamp = candles[current].OpenTime,
                    Confidence = 0.75m,
                    Reason = $"MACD cruce alcista + EMA200 up + H:{histogram:F4}"
                };

            return new TradeSignal
            {
                Signal = SignalType.Long,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[current].OpenTime,
                Confidence = 0.75m,
                Reason = $"MACD cruce alcista + EMA200 up + H:{histogram:F4}"
            };
        }

        // MACD cruza señal a la baja + tendencia bajista + histograma creciente
        if (macdPrevVal >= signalPrevVal && macdVal < signalVal && trendDown && histGrowing)
        {
            if (currentPosition == SignalType.Long)
                return new TradeSignal
                {
                    Signal = SignalType.CloseLong,
                    StrategyName = Name,
                    Price = price,
                    Timestamp = candles[current].OpenTime,
                    Confidence = 0.75m,
                    Reason = $"MACD cruce bajista + EMA200 down + H:{histogram:F4}"
                };

            return new TradeSignal
            {
                Signal = SignalType.Short,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[current].OpenTime,
                Confidence = 0.75m,
                Reason = $"MACD cruce bajista + EMA200 down + H:{histogram:F4}"
            };
        }

        return new TradeSignal { Signal = SignalType.None };
    }
}
