using Futuros.Bot.Models;
using Skender.Stock.Indicators;

namespace Futuros.Bot.Strategies;

/// <summary>
/// Estrategia mejorada: Triple EMA (21, 55, 200) + RSI + ATR filtro + EMA200 tendencia.
/// Solo opera a favor de la tendencia mayor (EMA200).
/// Requiere confirmación de volumen y ATR mínimo para evitar mercados laterales.
/// </summary>
public class TripleEmaRsiStrategy : IStrategy
{
    public string Name => "Triple EMA + RSI v2";
    public string Description => "EMA(21,55,200) + RSI(14) + ATR filter";

    public TradeSignal Evaluate(IReadOnlyList<CandleData> candles, SignalType? currentPosition)
    {
        if (candles.Count < 210)
            return new TradeSignal { Signal = SignalType.None };

        var quotes = candles.Select(c => c.ToQuote()).ToList();
        var ema21 = quotes.GetEma(21).ToList();
        var ema55 = quotes.GetEma(55).ToList();
        var ema200 = quotes.GetEma(200).ToList();
        var rsi = quotes.GetRsi(14).ToList();
        var atr = quotes.GetAtr(14).ToList();

        var i = candles.Count - 1;
        var ip = candles.Count - 2;

        var e21 = (decimal?)ema21[i].Ema;
        var e55 = (decimal?)ema55[i].Ema;
        var e200 = (decimal?)ema200[i].Ema;
        var r = (decimal?)rsi[i].Rsi;
        var atrVal = (decimal?)atr[i].Atr;

        var e21p = (decimal?)ema21[ip].Ema;
        var e55p = (decimal?)ema55[ip].Ema;

        if (e21 == null || e55 == null || e200 == null || r == null || atrVal == null ||
            e21p == null || e55p == null)
            return new TradeSignal { Signal = SignalType.None };

        var price = candles[i].Close;

        // Filtro ATR: evitar mercados sin volatilidad
        var atrPercent = atrVal.Value / price * 100;
        if (atrPercent < 0.05m)
            return new TradeSignal { Signal = SignalType.None };

        // Filtro de tendencia: EMA200 define la dirección permitida
        bool trendUp = price > e200;
        bool trendDown = price < e200;

        // Alineación de EMAs
        bool bullishAlign = e21 > e55;
        bool bearishAlign = e21 < e55;
        bool wasBullish = e21p > e55p;
        bool wasBearish = e21p < e55p;

        // RSI como filtro de momentum (más estricto)
        bool rsiLong = r > 45 && r < 75; // No comprar en sobrecompra
        bool rsiShort = r < 55 && r > 25; // No vender en sobreventa

        // Confirmación de volumen: vela actual > promedio de 20 velas
        decimal avgVolume = 0;
        for (int v = i - 20; v < i; v++)
            avgVolume += candles[v].Volume;
        avgVolume /= 20;
        bool volumeConfirm = candles[i].Volume > avgVolume * 0.8m;

        // Entrada Long: cruce EMA alcista + tendencia alcista + RSI favorable + volumen
        if (bullishAlign && !wasBullish && trendUp && rsiLong && volumeConfirm)
        {
            if (currentPosition == SignalType.Short)
                return new TradeSignal
                {
                    Signal = SignalType.CloseShort,
                    StrategyName = Name,
                    Price = price,
                    Timestamp = candles[i].OpenTime,
                    Confidence = 0.85m,
                    Reason = $"EMA21>EMA55 + precio>EMA200 + RSI {r:F1} + ATR {atrPercent:F3}%"
                };

            return new TradeSignal
            {
                Signal = SignalType.Long,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[i].OpenTime,
                Confidence = 0.85m,
                Reason = $"EMA21>EMA55 + precio>EMA200 + RSI {r:F1} + ATR {atrPercent:F3}%"
            };
        }

        // Entrada Short: cruce EMA bajista + tendencia bajista + RSI favorable + volumen
        if (bearishAlign && !wasBearish && trendDown && rsiShort && volumeConfirm)
        {
            if (currentPosition == SignalType.Long)
                return new TradeSignal
                {
                    Signal = SignalType.CloseLong,
                    StrategyName = Name,
                    Price = price,
                    Timestamp = candles[i].OpenTime,
                    Confidence = 0.85m,
                    Reason = $"EMA21<EMA55 + precio<EMA200 + RSI {r:F1} + ATR {atrPercent:F3}%"
                };

            return new TradeSignal
            {
                Signal = SignalType.Short,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[i].OpenTime,
                Confidence = 0.85m,
                Reason = $"EMA21<EMA55 + precio<EMA200 + RSI {r:F1} + ATR {atrPercent:F3}%"
            };
        }

        // Cierre por pérdida de tendencia (sin abrir posición contraria)
        if (currentPosition == SignalType.Long && bearishAlign && r < 40)
            return new TradeSignal
            {
                Signal = SignalType.CloseLong,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[i].OpenTime,
                Confidence = 0.7m,
                Reason = $"Pérdida de tendencia alcista + RSI {r:F1}"
            };

        if (currentPosition == SignalType.Short && bullishAlign && r > 60)
            return new TradeSignal
            {
                Signal = SignalType.CloseShort,
                StrategyName = Name,
                Price = price,
                Timestamp = candles[i].OpenTime,
                Confidence = 0.7m,
                Reason = $"Pérdida de tendencia bajista + RSI {r:F1}"
            };

        return new TradeSignal { Signal = SignalType.None };
    }
}
