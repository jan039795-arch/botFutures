using Futuros.Bot.Models;
using Skender.Stock.Indicators;

namespace Futuros.Bot.Strategies;

/// <summary>
/// Supertrend mejorado con EMA200 como filtro de tendencia + ADX para fuerza.
/// Entra en cruce del Supertrend O cuando ya está en tendencia confirmada (pullback entry).
/// </summary>
public class SupertrendStrategy : IStrategy
{
    private readonly int _atrPeriod;
    private readonly double _multiplier;

    public string Name => "Supertrend v2";
    public string Description => $"Supertrend({_atrPeriod}, {_multiplier}) + EMA200 + ADX";

    public SupertrendStrategy(int atrPeriod = 14, double multiplier = 3.5)
    {
        _atrPeriod = atrPeriod;
        _multiplier = multiplier;
    }

    public TradeSignal Evaluate(IReadOnlyList<CandleData> candles, SignalType? currentPosition)
    {
        if (candles.Count < 210)
            return new TradeSignal { Signal = SignalType.None };

        var quotes = candles.Select(c => c.ToQuote()).ToList();
        var stResults = quotes.GetSuperTrend(_atrPeriod, _multiplier).ToList();
        var ema200 = quotes.GetEma(200).ToList();
        var adx = quotes.GetAdx(14).ToList();
        var rsi = quotes.GetRsi(14).ToList();

        var current = candles.Count - 1;
        var prev = candles.Count - 2;

        var stNow = stResults[current];
        var stPrev = stResults[prev];
        var trend = (decimal?)ema200[current].Ema;
        var adxVal = (decimal?)adx[current].Adx;
        var rsiVal = (decimal?)rsi[current].Rsi;

        if (stNow.SuperTrend == null || stPrev.SuperTrend == null ||
            trend == null || adxVal == null || rsiVal == null)
            return new TradeSignal { Signal = SignalType.None };

        var price = candles[current].Close;
        var pricePrev = candles[prev].Close;
        var stVal = (decimal)stNow.SuperTrend;
        var stPrevVal = (decimal)stPrev.SuperTrend;

        bool trendUp = price > trend;
        bool trendDown = price < trend;
        bool isBullish = price > stVal;
        bool isBearish = price < stVal;

        // Solo operar con ADX > 20 (hay tendencia)
        if (adxVal < 20)
            return new TradeSignal { Signal = SignalType.None };

        // === SEÑAL POR CRUCE (alta confianza) ===

        // Supertrend cruza a alcista + tendencia up
        if (pricePrev <= stPrevVal && price > stVal && trendUp)
        {
            if (currentPosition == SignalType.Short)
                return new TradeSignal
                {
                    Signal = SignalType.CloseShort,
                    StrategyName = Name,
                    Price = price,
                    Timestamp = candles[current].OpenTime,
                    Confidence = 0.85m,
                    Reason = $"Cruce ST alcista ({stVal:F2}) + EMA200 up + ADX {adxVal:F1}"
                };

            return new TradeSignal
            {
                Signal = SignalType.Long,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[current].OpenTime,
                Confidence = 0.85m,
                Reason = $"Cruce ST alcista ({stVal:F2}) + EMA200 up + ADX {adxVal:F1}"
            };
        }

        // Supertrend cruza a bajista + tendencia down
        if (pricePrev >= stPrevVal && price < stVal && trendDown)
        {
            if (currentPosition == SignalType.Long)
                return new TradeSignal
                {
                    Signal = SignalType.CloseLong,
                    StrategyName = Name,
                    Price = price,
                    Timestamp = candles[current].OpenTime,
                    Confidence = 0.85m,
                    Reason = $"Cruce ST bajista ({stVal:F2}) + EMA200 down + ADX {adxVal:F1}"
                };

            return new TradeSignal
            {
                Signal = SignalType.Short,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[current].OpenTime,
                Confidence = 0.85m,
                Reason = $"Cruce ST bajista ({stVal:F2}) + EMA200 down + ADX {adxVal:F1}"
            };
        }

        // === SEÑAL POR TENDENCIA CONFIRMADA (sin cruce reciente) ===
        // Entra si no hay posición, el ST ya está alineado con EMA200, y RSI confirma momentum

        if (currentPosition == null)
        {
            // Long: ST alcista + EMA200 up + RSI muestra momentum alcista (pullback recovery)
            if (isBullish && trendUp && rsiVal > 50 && rsiVal < 70 && adxVal > 25)
            {
                // Confirmar que la vela actual es alcista (cierre > apertura)
                var candleUp = candles[current].Close > candles[current].Open;
                // Y que el precio se acercó al ST (pullback) en las últimas 5 velas
                bool hadPullback = false;
                for (int j = current - 5; j < current; j++)
                {
                    if (j < 0) continue;
                    var stJ = (decimal?)stResults[j].SuperTrend ?? 0;
                    var distPercent = (candles[j].Low - stJ) / stJ * 100;
                    if (distPercent < 0.3m) // Se acercó a menos de 0.3% del ST
                    {
                        hadPullback = true;
                        break;
                    }
                }

                if (candleUp && hadPullback)
                    return new TradeSignal
                    {
                        Signal = SignalType.Long,
                        StrategyName = Name,
                        Price = price,
                        Timestamp = candles[current].OpenTime,
                        Confidence = 0.7m,
                        Reason = $"ST alcista + pullback + RSI {rsiVal:F1} + ADX {adxVal:F1}"
                    };
            }

            // Short: ST bajista + EMA200 down + RSI muestra momentum bajista
            if (isBearish && trendDown && rsiVal < 50 && rsiVal > 30 && adxVal > 25)
            {
                // Confirmar que la vela actual es bajista
                var candleDown = candles[current].Close < candles[current].Open;
                // Y que el precio se acercó al ST (rally) en las últimas 5 velas
                bool hadRally = false;
                for (int j = current - 5; j < current; j++)
                {
                    if (j < 0) continue;
                    var stJ = (decimal?)stResults[j].SuperTrend ?? 0;
                    var distPercent = (stJ - candles[j].High) / stJ * 100;
                    if (distPercent < 0.3m) // Se acercó a menos de 0.3% del ST
                    {
                        hadRally = true;
                        break;
                    }
                }

                if (candleDown && hadRally)
                    return new TradeSignal
                    {
                        Signal = SignalType.Short,
                        StrategyName = Name,
                        Price = price,
                        Timestamp = candles[current].OpenTime,
                        Confidence = 0.7m,
                        Reason = $"ST bajista + rally rechazado + RSI {rsiVal:F1} + ADX {adxVal:F1}"
                    };
            }
        }

        return new TradeSignal { Signal = SignalType.None };
    }
}
