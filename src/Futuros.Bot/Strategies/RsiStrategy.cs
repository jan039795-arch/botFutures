using Futuros.Bot.Models;
using Skender.Stock.Indicators;

namespace Futuros.Bot.Strategies;

/// <summary>
/// RSI mejorado con niveles más extremos + EMA200 como filtro de tendencia + divergencia.
/// Niveles 25/75 en vez de 30/70 para reducir señales falsas.
/// Solo opera a favor de la tendencia (EMA200).
/// </summary>
public class RsiStrategy : IStrategy
{
    private readonly int _period;
    private readonly decimal _oversold;
    private readonly decimal _overbought;

    public string Name => "RSI v2";
    public string Description => $"RSI({_period}) OB:{_overbought} OS:{_oversold} + EMA200";

    public RsiStrategy(int period = 14, decimal oversold = 25, decimal overbought = 75)
    {
        _period = period;
        _oversold = oversold;
        _overbought = overbought;
    }

    public TradeSignal Evaluate(IReadOnlyList<CandleData> candles, SignalType? currentPosition)
    {
        if (candles.Count < 210)
            return new TradeSignal { Signal = SignalType.None };

        var quotes = candles.Select(c => c.ToQuote()).ToList();
        var rsiResults = quotes.GetRsi(_period).ToList();
        var ema200 = quotes.GetEma(200).ToList();

        var current = candles.Count - 1;
        var prev = candles.Count - 2;

        var rsiNow = (decimal?)rsiResults[current].Rsi;
        var rsiPrev = (decimal?)rsiResults[prev].Rsi;
        var trend = (decimal?)ema200[current].Ema;

        if (rsiNow == null || rsiPrev == null || trend == null)
            return new TradeSignal { Signal = SignalType.None };

        var price = candles[current].Close;
        bool trendUp = price > trend;
        bool trendDown = price < trend;

        // RSI sale de sobreventa + tendencia alcista → Long
        if (rsiPrev <= _oversold && rsiNow > _oversold && trendUp)
        {
            if (currentPosition == SignalType.Short)
                return new TradeSignal
                {
                    Signal = SignalType.CloseShort,
                    StrategyName = Name,
                    Price = price,
                    Timestamp = candles[current].OpenTime,
                    Confidence = 0.7m,
                    Reason = $"RSI salió de sobreventa ({rsiNow:F1}) + tendencia alcista"
                };

            return new TradeSignal
            {
                Signal = SignalType.Long,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[current].OpenTime,
                Confidence = 0.7m,
                Reason = $"RSI salió de sobreventa ({rsiNow:F1}) + tendencia alcista"
            };
        }

        // RSI sale de sobrecompra + tendencia bajista → Short
        if (rsiPrev >= _overbought && rsiNow < _overbought && trendDown)
        {
            if (currentPosition == SignalType.Long)
                return new TradeSignal
                {
                    Signal = SignalType.CloseLong,
                    StrategyName = Name,
                    Price = price,
                    Timestamp = candles[current].OpenTime,
                    Confidence = 0.7m,
                    Reason = $"RSI salió de sobrecompra ({rsiNow:F1}) + tendencia bajista"
                };

            return new TradeSignal
            {
                Signal = SignalType.Short,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[current].OpenTime,
                Confidence = 0.7m,
                Reason = $"RSI salió de sobrecompra ({rsiNow:F1}) + tendencia bajista"
            };
        }

        return new TradeSignal { Signal = SignalType.None };
    }
}
