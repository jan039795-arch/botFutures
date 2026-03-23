using Binance.Net.Clients;
using Binance.Net.Enums;
using Skender.Stock.Indicators;

namespace Futuros.Bot;

public static class DiagCheck
{
    public static async Task Run()
    {
        var client = new BinanceRestClient();
        var symbols = new[] { "BTCUSDT", "ETHUSDT", "SOLUSDT" };

        foreach (var symbol in symbols)
        {
            var klines = await client.UsdFuturesApi.ExchangeData.GetKlinesAsync(
                symbol, KlineInterval.FiveMinutes, limit: 250);

            var candles = klines.Data.Select(k => new Quote
            {
                Date = k.OpenTime, Open = k.OpenPrice, High = k.HighPrice,
                Low = k.LowPrice, Close = k.ClosePrice, Volume = k.Volume
            }).ToList();

            var st = candles.GetSuperTrend(14, 3.5).ToList();
            var ema200 = candles.GetEma(200).ToList();
            var adx = candles.GetAdx(14).ToList();

            var i = candles.Count - 1;
            var price = candles[i].Close;
            var stVal = (decimal?)st[i].SuperTrend;
            var stPrev = (decimal?)st[i - 1].SuperTrend;
            var pricePrev = candles[i - 1].Close;
            var ema = (decimal?)ema200[i].Ema;
            var adxVal = (decimal?)adx[i].Adx;

            // Check last 10 candles for crossover
            int lastCross = -1;
            for (int j = i; j > i - 10 && j > 1; j--)
            {
                var pP = candles[j - 1].Close;
                var pN = candles[j].Close;
                var sP = (decimal?)st[j - 1].SuperTrend ?? 0;
                var sN = (decimal?)st[j].SuperTrend ?? 0;
                if ((pP >= sP && pN < sN) || (pP <= sP && pN > sN))
                {
                    lastCross = i - j;
                    break;
                }
            }

            bool bearish = price < stVal;
            bool belowEma = price < ema;

            Console.WriteLine($"\n=== {symbol} ===");
            Console.WriteLine($"  Precio:      ${price:F2}");
            Console.WriteLine($"  SuperTrend:  ${stVal:F2} | {'(' + (bearish ? "BEARISH" : "BULLISH") + ')'}");
            Console.WriteLine($"  EMA200:      ${ema:F2} | Precio {(belowEma ? "DEBAJO" : "ENCIMA")} de EMA200");
            Console.WriteLine($"  ADX:         {adxVal:F1} | {(adxVal > 20 ? "Tendencia OK" : "SIN TENDENCIA (<20)")}");
            Console.WriteLine($"  Ultimo cruce ST: {(lastCross >= 0 ? $"hace {lastCross} velas" : "NO en ultimas 10 velas")}");

            // Diagnóstico
            if (bearish && !belowEma)
                Console.WriteLine($"  >> BLOQUEADO: ST es bearish pero precio ENCIMA de EMA200 → no permite Short");
            else if (bearish && belowEma && adxVal < 20)
                Console.WriteLine($"  >> BLOQUEADO: ADX {adxVal:F1} < 20 → sin tendencia suficiente");
            else if (bearish && belowEma && adxVal >= 20 && lastCross < 0)
                Console.WriteLine($"  >> BLOQUEADO: No hubo CRUCE reciente del Supertrend → ya estaba bearish");
            else if (!bearish)
                Console.WriteLine($"  >> Supertrend alcista, no hay señal Short");
            else
                Console.WriteLine($"  >> Condiciones para Short CUMPLIDAS");
        }
    }
}
