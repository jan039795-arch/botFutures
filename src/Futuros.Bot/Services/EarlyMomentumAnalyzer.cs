using Futuros.Bot.Models;

namespace Futuros.Bot.Services;

public sealed record EarlyMomentumMetrics
{
    public string Symbol { get; init; } = "";
    public DateTime CandleTime { get; init; }
    public decimal Price { get; init; }
    public decimal Change24h { get; init; }
    public decimal Return15m { get; init; }
    public decimal Return1h { get; init; }
    public decimal Rsi14 { get; init; }
    public decimal RelativeVolume { get; init; }
    public decimal AtrPercent { get; init; }
    public decimal DistanceFromHigh { get; init; }
    public decimal QuoteVolume24h { get; init; }
    public decimal FundingPercent { get; init; }
    public decimal BasisPercent { get; init; }
    public decimal OpenInterestUsd { get; init; }
    public decimal OpenInterestQuantity { get; init; }
    public DateTime OpenInterestTime { get; init; }
    public decimal SpreadPercent { get; init; }
    public DateTime QuoteTime { get; init; }
    public bool IsSetup { get; init; }
    public bool IsTechnicalConfirmation { get; init; }
    public decimal Score { get; init; }
    public string Reason { get; init; } = "";
}

public static class EarlyMomentumAnalyzer
{
    public static EarlyMomentumMetrics Analyze(
        string symbol,
        IReadOnlyList<CandleData> closedCandles,
        decimal marketPrice,
        decimal change24h,
        decimal quoteVolume24h,
        decimal fundingPercent,
        decimal basisPercent,
        decimal openInterestUsd)
    {
        if (closedCandles.Count < 30)
            throw new InvalidOperationException($"[{symbol}] Se requieren al menos 30 velas cerradas de 15m.");
        var candles = closedCandles.OrderBy(c => c.OpenTime).ToList();
        if (candles.Any(c => c.Open <= 0 || c.High <= 0 || c.Low <= 0 || c.Close <= 0 ||
                             c.Volume < 0 || c.High < Math.Max(c.Open, c.Close) ||
                             c.Low > Math.Min(c.Open, c.Close) || c.High < c.Low))
            throw new InvalidOperationException($"[{symbol}] OHLCV inválido.");
        if (candles.Select(c => c.OpenTime).Distinct().Count() != candles.Count)
            throw new InvalidOperationException($"[{symbol}] Hay velas duplicadas.");
        for (var i = 1; i < candles.Count; i++)
        {
            if (candles[i].OpenTime - candles[i - 1].OpenTime != TimeSpan.FromMinutes(15))
                throw new InvalidOperationException($"[{symbol}] Historia de 15m incompleta.");
        }

        var last = candles[^1];
        var return15m = Percent(last.Close, candles[^2].Close);
        var return1h = Percent(last.Close, candles[^5].Close);
        var rsi = Rsi(candles.Select(c => c.Close).ToList(), 14);
        var averageVolume = candles.Skip(candles.Count - 21).Take(20).Average(c => c.Volume);
        var relativeVolume = averageVolume > 0 ? last.Volume / averageVolume : 0;
        var recent = candles.TakeLast(24).ToList();
        var high = recent.Max(c => c.High);
        var distanceFromHigh = high > 0 ? (last.Close / high - 1m) * 100m : -100m;
        var atrPercent = AtrPercent(candles, 14);
        var previousHigh = candles.Skip(candles.Count - 21).Take(20).Max(c => c.High);
        var nearBreakout = previousHigh > 0 && last.Close >= previousHigh * 0.995m;

        // Setup deliberately starts before the old +30% "extended" boundary.
        var setup = change24h is >= 1m and <= 25m &&
            return1h is >= 2m and <= 15m &&
            rsi is >= 50m and <= 78m &&
            relativeVolume is >= 1.2m and <= 5m &&
            distanceFromHigh >= -6m && atrPercent <= 6m &&
            quoteVolume24h >= 20_000_000m &&
            Math.Abs(fundingPercent) <= 0.15m && Math.Abs(basisPercent) <= 1m;
        var confirmation = setup && return15m is >= 0.5m and <= 5.5m &&
            relativeVolume >= 1.5m && nearBreakout;
        var score = Math.Round(
            Math.Min(15m, change24h) * 1.2m +
            Math.Min(10m, return1h) * 2m +
            Math.Min(5m, relativeVolume) * 5m +
            Math.Min(5m, Math.Max(0m, return15m)) * 3m -
            Math.Abs(fundingPercent) * 20m - Math.Abs(basisPercent) * 4m,
            2);
        return new EarlyMomentumMetrics
        {
            Symbol = symbol,
            CandleTime = last.OpenTime,
            Price = marketPrice,
            Change24h = change24h,
            Return15m = return15m,
            Return1h = return1h,
            Rsi14 = rsi,
            RelativeVolume = relativeVolume,
            AtrPercent = atrPercent,
            DistanceFromHigh = distanceFromHigh,
            QuoteVolume24h = quoteVolume24h,
            FundingPercent = fundingPercent,
            BasisPercent = basisPercent,
            OpenInterestUsd = openInterestUsd,
            IsSetup = setup,
            IsTechnicalConfirmation = confirmation,
            Score = score,
            Reason = $"24h {change24h:+0.0;-0.0;0.0}% | 1h {return1h:+0.0;-0.0;0.0}% | " +
                     $"15m {return15m:+0.0;-0.0;0.0}% | RSI {rsi:F1} | Vol {relativeVolume:F2}x | " +
                     $"ATR {atrPercent:F1}% | high {distanceFromHigh:F1}% | OI ${openInterestUsd:F0}"
        };
    }

    private static decimal Percent(decimal current, decimal previous) =>
        previous > 0 ? (current / previous - 1m) * 100m : 0;

    private static decimal Rsi(IReadOnlyList<decimal> closes, int period)
    {
        decimal gain = 0, loss = 0;
        for (var i = 1; i <= period; i++)
        {
            var change = closes[i] - closes[i - 1];
            gain += Math.Max(0, change);
            loss += Math.Max(0, -change);
        }
        gain /= period;
        loss /= period;
        for (var i = period + 1; i < closes.Count; i++)
        {
            var change = closes[i] - closes[i - 1];
            gain = (gain * (period - 1) + Math.Max(0, change)) / period;
            loss = (loss * (period - 1) + Math.Max(0, -change)) / period;
        }
        if (loss == 0) return gain > 0 ? 100m : 50m;
        return 100m - 100m / (1m + gain / loss);
    }

    private static decimal AtrPercent(IReadOnlyList<CandleData> candles, int period)
    {
        decimal total = 0;
        for (var i = candles.Count - period; i < candles.Count; i++)
        {
            var previous = candles[i - 1].Close;
            total += Math.Max(candles[i].High - candles[i].Low,
                Math.Max(Math.Abs(candles[i].High - previous), Math.Abs(candles[i].Low - previous)));
        }
        return candles[^1].Close > 0 ? total / period / candles[^1].Close * 100m : 100m;
    }
}
