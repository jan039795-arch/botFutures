using Futuros.Bot.Models;

namespace Futuros.Bot.Services;

internal sealed record OpportunityExitRules(
    int Leverage, decimal StopLoss, decimal TakeProfit, decimal TrailingStop,
    decimal TrailingActivation, int MaximumHoldingHours, decimal MomentumReversal,
    decimal ProfitLockActivation, decimal ProfitLockRetraceFraction, decimal ProfitLockBreakevenFloor);

internal sealed record OpportunityCandleStep(
    DateTime OpenTime, decimal PeakPnlPercent, decimal ClosePnlPercent,
    decimal? ExitPrice, decimal GrossPnlPercent, string? ExitReason, bool BothLevelsTouched)
{
    // OHLC cannot reveal the intrabar fill time. Use candle close consistently,
    // not restart time, for funding, holding time, cooldown and the audit ledger.
    public DateTime ExitTime => OpenTime.AddHours(1);
}

internal static class OpportunityCandleRecovery
{
    public static DateTime Hour(DateTime time) =>
        new(time.Year, time.Month, time.Day, time.Hour, 0, 0, DateTimeKind.Utc);

    public static DateTime FirstPending(OpportunityPaperPosition position) =>
        position.LastProcessedCandleTime < Hour(position.EntryTime)
            ? Hour(position.EntryTime)
            : position.LastProcessedCandleTime.AddHours(1);

    // Pure planning: failures or a dry run never advance the persisted checkpoint.
    public static List<OpportunityCandleStep> Plan(
        OpportunityPaperPosition position, IEnumerable<CandleData> market,
        DateTime asOf, OpportunityExitRules rules)
    {
        var first = FirstPending(position);
        var end = Hour(asOf);
        var candles = market.Where(c => c.OpenTime < end).OrderBy(c => c.OpenTime).ToList();
        if (candles.Select(c => c.OpenTime).Distinct().Count() != candles.Count)
            throw new InvalidOperationException($"[{position.Symbol}] Velas duplicadas; recuperación detenida.");
        var byTime = candles.ToDictionary(c => c.OpenTime);
        // Refuse partial HTTP responses instead of silently jumping over a gap.
        for (var time = first; time < end; time = time.AddHours(1))
        {
            if (!byTime.TryGetValue(time, out var candle) || candle.Low <= 0 ||
                candle.High < Math.Max(candle.Open, candle.Close) ||
                candle.Low > Math.Min(candle.Open, candle.Close))
                throw new InvalidOperationException($"[{position.Symbol}] Vela ausente/inválida {time:u}; recuperación detenida.");
        }

        decimal Pnl(decimal price) => (position.Direction == SignalType.Long
            ? price / position.EntryPrice - 1m
            : (position.EntryPrice - price) / position.EntryPrice) * 100m * rules.Leverage;

        var steps = new List<OpportunityCandleStep>();
        var peak = position.PeakPnlPercent;
        for (var time = first; time < end; time = time.AddHours(1))
        {
            var candle = byTime[time];
            var closePnl = Pnl(candle.Close);
            // Do not use pre-entry extremes of a partially held candle.
            var fullCandle = candle.OpenTime >= position.EntryTime;
            var worst = fullCandle
                ? Pnl(position.Direction == SignalType.Long ? candle.Low : candle.High) : closePnl;
            var best = fullCandle
                ? Pnl(position.Direction == SignalType.Long ? candle.High : candle.Low) : closePnl;

            // El bloqueo de ganancias se decide con el pico ANTERIOR a esta
            // vela (no le da crédito a una vela por un pico que ella misma
            // pudo generar justo antes de desplomarse); el trailing clásico
            // sigue usando el pico ya actualizado, igual que siempre.
            var priorPeak = peak;
            peak = Math.Max(peak, best);

            var locked = priorPeak >= rules.ProfitLockActivation;
            var effectiveStop = locked
                ? Math.Max(rules.ProfitLockBreakevenFloor, priorPeak * (1m - rules.ProfitLockRetraceFraction))
                : -rules.StopLoss;
            var stop = worst <= effectiveStop;
            // Una vez bloqueada la ganancia no perseguimos un TP fijo: se
            // deja correr al ganador y el propio bloqueo decide la salida.
            var take = !locked && best >= rules.TakeProfit;
            decimal? exitPrice = null;
            var gross = closePnl;
            string? reason = null;
            var fill = PaperExecution.Evaluate(candle, position.EntryTime, position.EntryPrice,
                position.Direction, rules.Leverage, priorPeak, rules.StopLoss, rules.TakeProfit,
                rules.TrailingStop, rules.TrailingActivation, locked, effectiveStop);
            peak = fill.Peak; gross = fill.Gross; exitPrice = fill.Price; reason = fill.Reason;
            if (reason is null && candle.OpenTime.AddHours(1) - position.EntryTime >= TimeSpan.FromHours(rules.MaximumHoldingHours))
            {
                exitPrice = candle.Close;
                reason = "Tiempo máximo";
            }
            else if (reason is null && !locked && Enumerable.Range(1, 4).All(hours => byTime.ContainsKey(time.AddHours(-hours))))
            {
                var return4h = (candle.Close / byTime[time.AddHours(-4)].Close - 1m) * 100m;
                var reversed = position.Direction == SignalType.Long
                    ? return4h <= -rules.MomentumReversal : return4h >= rules.MomentumReversal;
                if (reversed)
                {
                    exitPrice = candle.Close;
                    reason = $"Reversión 4h {return4h:+0.0;-0.0;0.0}%";
                }
            }
            steps.Add(new(time, peak, closePnl, exitPrice, gross, reason, fill.Ambiguous));
            if (reason is not null) break;
        }
        return steps;
    }
}
