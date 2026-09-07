using Futuros.Bot.Models;
using Futuros.Bot.Services;

namespace Futuros.Bot.Backtesting;

internal static class OpportunityRecoverySelfTest
{
    public static bool Run()
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            assertions++;
        }
        void Reject(Action action, string message)
        {
            var rejected = false;
            try { action(); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected, message);
        }
        try
        {
            var hour = new DateTime(2026, 9, 2, 18, 0, 0, DateTimeKind.Utc);
            var rules = new OpportunityExitRules(10, 8m, 15m, 3m, 6m, 36, 4m, 12m, 0.35m, 2m);
            var position = new OpportunityPaperPosition
            {
                Symbol = "TESTUSDT", Direction = SignalType.Long, EntryPrice = 100m,
                EntryTime = hour.AddHours(-1), LastProcessedCandleTime = hour.AddHours(-1),
                MarginUsed = 100m
            };
            CandleData Bar(int offset, decimal high = 100.1m, decimal low = 99.9m, decimal close = 100m) =>
                new() { OpenTime = hour.AddHours(offset), Open = 100m, High = high, Low = low, Close = close };
            List<OpportunityCandleStep> Plan(OpportunityPaperPosition p, IEnumerable<CandleData> bars,
                DateTime time, OpportunityExitRules? r = null) => OpportunityCandleRecovery.Plan(p, bars, time, r ?? rules);

            var missed = Enumerable.Range(-4, 16).Select(i => Bar(i)).ToList();
            missed[4] = Bar(0, 102m, 99m, 101m);
            missed[^1] = Bar(11, 103m, 100m, 102m);
            var result = Plan(position, missed, hour.AddHours(12));
            Check(result.Count == 1 && result[0].ExitReason == "Stop Loss", "Must replay earliest stop, not latest TP (>8h gap)");
            Check(result[0].ExitPrice == 99.2m && result[0].GrossPnlPercent == -8m, "SL price/risk unchanged");
            Check(result[0].BothLevelsTouched, "Ambiguous OHLC must be auditable");
            Check(result[0].ExitTime == hour.AddHours(1), "Exit/funding timestamp must not use restart time");
            Check(position.LastProcessedCandleTime == hour.AddHours(-1) && position.PeakPnlPercent == 0,
                "Planning must not mutate checkpoint before funding succeeds");

            // Exact affected paper entry and first omitted Binance hourly candle.
            var btw = position with { Symbol = "BTWUSDT", EntryPrice = 0.46726m,
                EntryTime = hour.AddHours(-1).AddSeconds(24.7115816), PeakPnlPercent = 9.887428840474254m };
            var actual = new CandleData { OpenTime = hour, Open = 0.47191m, High = 0.525m, Low = 0.40903m, Close = 0.50067m };
            result = Plan(btw, [actual], hour.AddHours(1));
            var priorTrailingPrice = btw.EntryPrice * (1m + (btw.PeakPnlPercent - rules.TrailingStop) / 1000m);
            Check(result.Single().ExitPrice == priorTrailingPrice && result[0].BothLevelsTouched, "BTW: prior active trailing stop wins ambiguous bar");

            result = Plan(position with { Direction = SignalType.Short }, [Bar(0, 101m, 98m)], hour.AddHours(1));
            Check(result[0].ExitReason == "Stop Loss" && result[0].ExitPrice == 100.8m, "Short both-level SL priority");
            result = Plan(position, [Bar(0, 102m, 99.9m, 101m)], hour.AddHours(1));
            Check(result[0].ExitReason == "Take Profit" && result[0].ExitPrice == 101.5m, "Long TP retained");
            result = Plan(position with { Direction = SignalType.Short }, [Bar(0, 100.1m, 98m, 99m)], hour.AddHours(1));
            Check(result[0].ExitReason == "Take Profit" && result[0].ExitPrice == 98.5m, "Short TP retained");

            // Bloqueo de ganancias: una vez que el pico (ANTERIOR a la vela)
            // supera ProfitLockActivation, un desplome que hubiera tocado el
            // -8% fijo debe salir en el nivel bloqueado, no en -8%, y el TP
            // fijo de 15% deja de forzar la salida.
            var lockUp = new CandleData { OpenTime = hour, Open = 100m, High = 101.3m, Low = 99.9m, Close = 101.1m };
            var lockDown = new CandleData { OpenTime = hour.AddHours(1), Open = 96m, High = 100.2m, Low = 95m, Close = 96m };
            result = Plan(position, [lockUp, lockDown], hour.AddHours(2));
            Check(result.Count == 2 && result[0].ExitReason is null, "First candle only builds peak to 13%, no exit yet");
            Check(result[1].ExitReason == "Bloqueo de ganancias", "Second candle must exit via profit lock, not -8% SL or 15% TP");
            Check(result[1].GrossPnlPercent == -40m, "Gap loss must not be replaced by a fictitious protected profit");
            Check(result[1].ExitPrice == 96m, "Gap fills at first observed executable opening price");
            Check(result[1].PeakPnlPercent == 13m, "Recorded peak still reflects the true max (13%)");

            // Piso de breakeven: con parámetros que harían que pico*(1-retrace)
            // caiga por debajo del piso, debe prevalecer el piso.
            var floorRules = rules with { ProfitLockActivation = 1m, ProfitLockRetraceFraction = 0.9m };
            var atActivation = position with { PeakPnlPercent = 1m };
            result = Plan(atActivation, [new CandleData { OpenTime = hour, Open = 100m, High = 100.05m, Low = 99.99m, Close = 100m }],
                hour.AddHours(1), floorRules);
            Check(result[0].ExitReason == "Bloqueo de ganancias" && result[0].GrossPnlPercent == 0m,
                "Opening gap below breakeven protection cannot manufacture profit");

            var partial = position with { EntryTime = hour.AddMinutes(10), LastProcessedCandleTime = DateTime.MinValue };
            result = Plan(partial, [Bar(-1, 110m, 90m), Bar(0, 110m, 90m), Bar(1, 110m, 90m)], hour.AddHours(1).AddMinutes(30));
            Check(result.Count == 1 && result[0].ExitReason is null && result[0].PeakPnlPercent == 0,
                "Ignore pre-entry extremes, pre-entry candles and unclosed candle");
            result = Plan(partial, [Bar(0, 110m, 90m, 99m)], hour.AddHours(1));
            Check(result[0].ExitReason == "Stop Loss", "Partial candle close still enforces stop");

            result = Plan(position, [Bar(0, 100.8m, 99.9m, 100.7m), Bar(1, 100.7m, 99.9m, 100.4m)], hour.AddHours(2));
            Check(result.Count == 2 && result[0].ExitReason is null && result[1].ExitReason!.StartsWith("Trailing"),
                "Trailing peak must evolve chronologically");
            Check(result[1].ExitPrice == 100m, "Prior trailing stop crossed by opening gap fills at open");
            var held = Plan(position, Enumerable.Range(0, 4).Select(i => Bar(i)), hour.AddHours(4), rules with { MaximumHoldingHours = 3 });
            Check(held.Count == 2 && held[1].ExitReason == "Tiempo máximo", "Holding time must use each historical candle, not wall clock");

            var reversalBars = Enumerable.Range(-4, 6).Select(i => Bar(i)).ToList();
            reversalBars[0] = new CandleData { OpenTime = hour.AddHours(-4), Open = 105m, High = 105m, Low = 105m, Close = 105m };
            result = Plan(position, reversalBars, hour.AddHours(2));
            Check(result.Count == 1 && result[0].ExitReason!.StartsWith("Reversión"), "4h reversal must use that candle's lookback");

            result = Plan(position, [Bar(0), Bar(1)], hour.AddHours(2));
            Check(result.Count == 2 && result.All(s => s.ExitReason is null), "All neutral pending candles processed");
            var checkpoint = position with { LastProcessedCandleTime = result[^1].OpenTime, PeakPnlPercent = result[^1].PeakPnlPercent };
            Check(Plan(checkpoint, [Bar(0), Bar(1)], hour.AddHours(2)).Count == 0, "Second recovery must not replay a processed candle");
            Check(Plan(position, [Bar(0)], hour.AddMinutes(30)).Count == 0, "No exit on an unclosed candle");
            Reject(() => Plan(position, [Bar(0), Bar(2)], hour.AddHours(3)), "Missing middle candle must fail closed");
            Reject(() => Plan(position, [Bar(1)], hour.AddHours(2)), "Missing first candle must fail closed");
            Reject(() => Plan(position, [Bar(0)], hour.AddHours(2)), "Truncated history must fail closed");
            Reject(() => Plan(position, [], hour.AddHours(1)), "Empty HTTP history must fail closed");
            Reject(() => Plan(position, [Bar(0), Bar(0)], hour.AddHours(1)), "Duplicate candles must fail closed");
            Reject(() => Plan(position, [Bar(0, 100m, 0m)], hour.AddHours(1)), "Invalid OHLC must fail closed");

            Console.WriteLine($"OPPORTUNITY RECOVERY SELF-TEST: OK ({assertions} assertions, offline, PAPER ONLY)");
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"OPPORTUNITY RECOVERY SELF-TEST: FAILED after {assertions} assertions: {ex.Message}");
            return false;
        }
    }
}
