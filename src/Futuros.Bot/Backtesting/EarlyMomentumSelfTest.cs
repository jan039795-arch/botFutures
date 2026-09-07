using Futuros.Bot.Models;
using Futuros.Bot.Services;

namespace Futuros.Bot.Backtesting;

internal static class EarlyMomentumSelfTest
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
            try { action(); }
            catch (InvalidOperationException) { assertions++; return; }
            throw new InvalidOperationException(message);
        }

        try
        {
            var start = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
            var closes = Enumerable.Range(0, 40)
                .Select(i => i % 2 == 0 ? 100.0m : 99.8m).ToArray();
            closes[35] = 100.0m; closes[36] = 100.3m; closes[37] = 100.7m;
            closes[38] = 101.2m; closes[39] = 102.0m;
            var candles = closes.Select((close, i) => new CandleData
            {
                OpenTime = start.AddMinutes(15 * i), Open = close - 0.05m,
                High = close + 0.10m, Low = close - 0.10m, Close = close,
                Volume = i == 39 ? 200m : 100m
            }).ToList();

            EarlyMomentumMetrics Analyze(IReadOnlyList<CandleData>? bars = null, decimal change = 8m,
                decimal volume = 50_000_000m, decimal funding = 0.01m, decimal basis = 0.05m) =>
                EarlyMomentumAnalyzer.Analyze("TESTUSDT", bars ?? candles, 102m, change,
                    volume, funding, basis, 25_000_000m);

            var signal = Analyze();
            Check(signal.IsSetup, "La aceleración temprana válida debe entrar en vigilancia.");
            Check(signal.IsTechnicalConfirmation, "La vela posterior debe confirmar precio, volumen y ruptura.");
            Check(signal.Return1h is >= 2m and <= 15m, "El retorno de 1h debe estar en la ventana temprana.");
            Check(signal.Return15m is >= 0.5m and <= 5.5m, "La confirmación 15m debe evitar velas exhaustas.");
            Check(signal.RelativeVolume >= 1.5m, "La confirmación requiere volumen relativo.");
            Check(!Analyze(change: 30m).IsSetup, "No debe perseguir movimientos ya extendidos.");
            Check(!Analyze(volume: 10_000_000m).IsSetup, "Debe rechazar contratos ilíquidos.");
            Check(!Analyze(funding: 0.20m).IsSetup, "Debe rechazar funding extremo.");
            var quiet = candles.Select(c => c with { Volume = 100m }).ToList();
            Check(!Analyze(quiet).IsTechnicalConfirmation, "Sin expansión de volumen no hay confirmación.");
            Reject(() => Analyze(candles.Take(20).ToList()), "Historia insuficiente debe fallar cerrado.");
            var gap = candles.Where((_, i) => i != 20).ToList();
            Reject(() => Analyze(gap), "Una vela faltante debe fallar cerrado.");
            var bad = candles.ToList(); bad[10] = bad[10] with { Low = 0m };
            Reject(() => Analyze(bad), "OHLC inválido debe fallar cerrado.");

            Console.WriteLine($"EARLY MOMENTUM SELF-TEST: OK ({assertions} assertions, offline, PAPER ONLY)");
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"EARLY MOMENTUM SELF-TEST: FAILED after {assertions} assertions: {ex.Message}");
            return false;
        }
    }
}
