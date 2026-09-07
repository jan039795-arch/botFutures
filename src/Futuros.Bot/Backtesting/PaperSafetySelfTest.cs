using Futuros.Bot.Models;
using Futuros.Bot.Services;

namespace Futuros.Bot.Backtesting;

internal static class PaperSafetySelfTest
{
    public static bool Run()
    {
        var checks = 0;
        void Check(bool valid, string label) { if (!valid) throw new Exception(label); checks++; }
        void Reject(Action action, string label)
        {
            try { action(); } catch (InvalidOperationException) { checks++; return; }
            throw new Exception(label);
        }
        try
        {
            var time = new DateTime(2026, 9, 7, 12, 0, 0, DateTimeKind.Utc);
            var bar = new CandleData { OpenTime = time, Open = 100, High = 102, Low = 98, Close = 100 };
            PaperExecution.Fill Fill(CandleData b, SignalType side = SignalType.Long, DateTime? entry = null, decimal peak = 0) =>
                PaperExecution.Evaluate(b, entry ?? time.AddHours(-1), 100, side, 10, peak, 8, 15, 3, 6);
            Reject(() => PaperExecution.ValidPrice(0), "Zero quote must fail closed");
            Reject(() => PaperExecution.ValidPrice(-1), "Negative quote must fail closed");
            Check(PaperExecution.ValidPrice(1) == 1, "Valid quote retained");
            Check(Fill(bar).Price == 99.2m && Fill(bar).Ambiguous, "Long ambiguous candle stop first");
            Check(Fill(bar, SignalType.Short).Price == 100.8m, "Short stop first");
            Check(Fill(bar with { Open = 98 }).Price == 98, "Adverse long gap");
            Check(Fill(bar with { Open = 102 }, SignalType.Short).Price == 102, "Adverse short gap");
            Check(Fill(bar, entry: time.AddMinutes(5)).Price is null, "No pre-entry extremes");
            Check(Fill(bar with { Close = 98 }, entry: time.AddMinutes(5)).Price == 98, "Partial entry bar close, not optimistic stop");
            Check(Fill(bar with { High = 100.8m, Low = 99.9m, Close = 100.3m }).Price is null, "No retrospective intrabar trailing");
            Check(Fill(bar with { Open = 100.7m, High = 100.8m, Low = 100.2m, Close = 100.3m }, peak: 8).Price == 100.5m, "Previously active trailing stop");
            Reject(() => Fill(bar with { Low = 0 }), "Bad OHLC");
            var growth = PaperExecution.OpenInterestGrowth(100, time.AddMinutes(-15), 100, time, time.AddMinutes(-15), time.AddSeconds(10));
            Check(growth == 0, "Constant contract quantity cannot pass due to price rise");
            Check(PaperExecution.OpenInterestGrowth(100, time.AddMinutes(-15), 101, time, time.AddMinutes(-15), time.AddSeconds(10)) == 1, "Quantity growth");
            Check(PaperExecution.OpenInterestGrowth(100, time.AddMinutes(-30), 101, time, time.AddMinutes(-15), time) == decimal.MinValue, "Skipped OI interval rejected");
            Check(PaperExecution.OpenInterestGrowth(100, time.AddMinutes(-15), 101, time, time.AddMinutes(-15), time.AddMinutes(15)) == decimal.MinValue, "Stale OI rejected");
            Check(PaperExecution.OpenInterestGrowth(0, time.AddMinutes(-15), 101, time, time.AddMinutes(-15), time) == decimal.MinValue, "Missing legacy OI cannot confirm");
            var risk = PaperExecution.VolatilityRisk(3500, .25m, 1.4m, 10, 6, 1.4m, 1);
            Check(risk.Stop == 14 && risk.Take == 28, "ATR 1x and TP 2R");
            Check(Math.Abs(risk.Margin * (risk.Stop + 1.4m) / 100m - 8.75m) < 0.00000001m, "Same dollar risk including costs");
            var wide = PaperExecution.VolatilityRisk(3500, .25m, 1.4m, 10, 6, 1.4m, 1.5m);
            Check(wide.Margin < risk.Margin, "Wider stop lowers size");
            Check(!PaperExecution.EntryAllowed(3430, [(time, -70m)], 2, time), "Daily limit persisted through ledger");
            Check(PaperExecution.EntryAllowed(3430, [(time.AddDays(-1), -70m)], 2, time), "New UTC day can trade");
            Console.WriteLine($"PAPER SAFETY SELF-TEST: OK ({checks} assertions, offline)");
            return true;
        }
        catch (Exception ex) { Console.Error.WriteLine($"PAPER SAFETY FAILED after {checks}: {ex.Message}"); return false; }
    }
}
