using Futuros.Bot.Models;

namespace Futuros.Bot.Services;

// Shared conservative OHLC model. Intrabar order is unknown: adverse stop wins
// ties. Only previously active trailing levels may execute inside this bar.
internal static class PaperExecution
{
    public const string Version = "PAPER-20260907-R2";
    public static DateTime TestEnd(string? configured, DateTime originalEnd) =>
        string.IsNullOrWhiteSpace(configured) ? originalEnd : DateTime.Parse(configured,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);

    public static decimal OpenInterestGrowth(decimal previous, DateTime previousTime,
        decimal current, DateTime currentTime, DateTime candleTime, DateTime now) =>
        previous > 0 && current > 0 && currentTime - previousTime == TimeSpan.FromMinutes(15) &&
        currentTime == candleTime.AddMinutes(15) && now >= currentTime && now - currentTime < TimeSpan.FromMinutes(15)
            ? (current / previous - 1m) * 100m : decimal.MinValue;

    public static (decimal Stop, decimal Take, decimal Margin) VolatilityRisk(decimal balance,
        decimal riskPercent, decimal atrPercent, int leverage, decimal minimumStop, decimal cost, decimal atrMultiplier)
    {
        if (balance <= 0 || riskPercent <= 0 || atrPercent <= 0 || leverage <= 0 || atrMultiplier <= 0 || cost < 0)
            throw new InvalidOperationException("Parámetros ATR/riesgo inválidos.");
        var stop = Math.Max(minimumStop, atrPercent * leverage * atrMultiplier);
        return (stop, stop * 2m, Math.Min(balance * riskPercent / (stop + cost), balance * 0.10m));
    }
    internal sealed record Fill(decimal Peak, decimal Gross, decimal? Price, string? Reason, bool Ambiguous);

    public static decimal ValidPrice(decimal price)
    {
        if (price <= 0) throw new InvalidOperationException("Cotización inválida; equity y órdenes PAPER no se actualizan.");
        return price;
    }

    public static Fill Evaluate(CandleData candle, DateTime entryTime, decimal entryPrice,
        SignalType direction, int leverage, decimal peak, decimal stop, decimal take,
        decimal trailing, decimal activation, bool profitLocked = false, decimal? protectedStop = null)
    {
        ValidPrice(entryPrice);
        if (leverage <= 0 || candle.Open <= 0 || candle.Close <= 0 || candle.Low <= 0 ||
            candle.High < Math.Max(candle.Open, candle.Close) || candle.Low > Math.Min(candle.Open, candle.Close))
            throw new InvalidOperationException("OHLC inválido; checkpoint no avanza.");
        decimal Pnl(decimal p) => (p / entryPrice - 1m) * (direction == SignalType.Long ? 1 : -1) * 100m * leverage;
        decimal Price(decimal p) => entryPrice * (1m + p / 100m / leverage * (direction == SignalType.Long ? 1 : -1));
        var full = candle.OpenTime >= entryTime;
        var close = Pnl(candle.Close);
        var worst = full ? Pnl(direction == SignalType.Long ? candle.Low : candle.High) : close;
        var best = full ? Pnl(direction == SignalType.Long ? candle.High : candle.Low) : close;
        var threshold = protectedStop ?? -stop;
        var stopReason = profitLocked ? "Bloqueo de ganancias" : "Stop Loss";
        if (!profitLocked && trailing > 0 && peak >= activation && peak - trailing > threshold)
        { threshold = peak - trailing; stopReason = "Trailing (nivel previo)"; }
        var stopTouched = worst <= threshold;
        var takeTouched = !profitLocked && take > 0 && best >= take;
        var newPeak = Math.Max(peak, best);
        // For a partially held entry bar only its close is observable post-entry.
        // For gaps a stop fills at the worse opening price, not the guaranteed stop.
        if (stopTouched)
        {
            var gross = full ? Math.Min(threshold, Pnl(candle.Open)) : close;
            return new(newPeak, gross, Price(gross), stopReason, stopTouched && takeTouched);
        }
        if (takeTouched)
        {
            var gross = full ? take : close;
            return new(newPeak, gross, Price(gross), "Take Profit", false);
        }
        return new(newPeak, close, null, null, false);
    }

    public static bool EntryAllowed(decimal balance, IEnumerable<(DateTime Time, decimal Pnl)> trades,
        decimal dailyLimitPercent, DateTime now)
    {
        var today = trades.Where(t => t.Time.Date == now.Date && t.Time <= now).Sum(t => t.Pnl);
        var opening = balance - today;
        return balance > 0 && (opening <= 0 || -today / opening * 100m < dailyLimitPercent);
    }
}
