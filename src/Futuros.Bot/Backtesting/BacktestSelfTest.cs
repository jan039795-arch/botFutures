using Futuros.Bot.Models;
using Futuros.Bot.Services;
using Futuros.Bot.Strategies;

namespace Futuros.Bot.Backtesting;

public static class BacktestSelfTest
{
    public static async Task<bool> RunAsync(
        BacktestService backtester,
        AdvancedBacktestService advanced)
    {
        try
        {
            var candles = CreateSyntheticCandles(1_200);
            var options = backtester.CreateOptions(1_000m) with
            {
                StopLossPercent = 6m,
                TakeProfitPercent = 10m,
                TrailingActivationPercent = 6m,
                TrailingStopPercent = 3m,
                FeePercentPerSide = 0.04m,
                SlippagePercentPerSide = 0.02m,
                RiskPerTradePercent = 1m,
                MaxPositionMarginPercent = 20m,
                WarmupCandles = 50,
                IndicatorLookbackCandles = 100,
                MinimumTrades = 3
            };

            var candidates = new List<StrategyCandidate>
            {
                new("periodic-20", "selftest", "Periodic 20", () => new PeriodicStrategy(20, 8)),
                new("periodic-35", "selftest", "Periodic 35", () => new PeriodicStrategy(35, 12))
            };
            var profiles = new List<BacktestProfile>
            {
                new("base", "Base", options),
                new("tight", "Tight", options with { StopLossPercent = 4m, TakeProfitPercent = 7m })
            };

            var baseline = backtester.RunBacktest(candidates[0].Factory(), candles, options);
            Assert(baseline.TotalTrades > 0, "el simulador no generó trades");
            Assert(baseline.EquityCurve.Count > 0, "no se generó curva de capital");
            Assert(baseline.FinalBalance >= 0, "el balance final es inválido");
            Assert(baseline.MaxDrawdown >= 0, "el drawdown es inválido");
            Assert(baseline.Trades.All(t => t.PositionMargin > 0), "hay trades sin margen");
            Assert(baseline.Trades.All(t => t.CostPercent > 0), "no se modelaron costos");

            var candleReading = CandleMarketAnalyzer.Analyze(candles, 12, 40);
            Assert(candleReading.HasForecast, "la lectura de velas no produjo pronóstico");
            Assert(candleReading.AnalogCount == 40, "la lectura no respetó el número de analogías");
            Assert(candleReading.BullishProbability is >= 0 and <= 1, "probabilidad de velas inválida");
            Assert(candleReading.Confidence is >= 0 and <= 1, "confianza de velas inválida");

            var analogOptions = options with
            {
                WarmupCandles = 230,
                IndicatorLookbackCandles = 600
            };
            var analogResult = backtester.RunBacktest(
                new RegimeAnalogStrategy(),
                candles,
                analogOptions);
            Assert(analogResult.FinalBalance >= 0, "el backtest por analogías produjo balance inválido");
            var donchianResult = backtester.RunBacktest(
                new DonchianBreakoutStrategy(),
                candles,
                analogOptions);
            var pullbackResult = backtester.RunBacktest(
                new TrendPullbackStrategy(),
                candles,
                analogOptions);
            Assert(donchianResult.FinalBalance >= 0, "Donchian produjo balance inválido");
            Assert(pullbackResult.FinalBalance >= 0, "pullback produjo balance inválido");

            var sweep = await advanced.RunSweepAsync(candidates, profiles, candles, maxParallelism: 2);
            Assert(sweep.Count == candidates.Count * profiles.Count, "el sweep perdió combinaciones");
            Assert(sweep.SequenceEqual(sweep.OrderByDescending(r => r.Score)), "el ranking no está ordenado");

            var walkForward = await advanced.RunWalkForwardAsync(
                candidates,
                profiles,
                candles,
                folds: 2,
                trainFraction: 0.65m);
            Assert(walkForward.Folds.Count == 2, "walk-forward no produjo los folds esperados");
            Assert(walkForward.Folds.All(f => f.TestStart > f.TrainStart), "ventanas walk-forward inválidas");

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("SELF-TEST BACKTEST: OK");
            Console.ResetColor();
            Console.WriteLine(
                $"  Trades base: {baseline.TotalTrades} | Sweep: {sweep.Count} runs | " +
                $"WF: {walkForward.Folds.Count} folds | Analogías: {candleReading.AnalogCount}");
            return true;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"SELF-TEST BACKTEST: FALLO - {ex.Message}");
            Console.ResetColor();
            return false;
        }
    }

    private static List<CandleData> CreateSyntheticCandles(int count)
    {
        var candles = new List<CandleData>(count);
        var time = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        decimal previousClose = 100m;

        for (var i = 0; i < count; i++)
        {
            var trend = i % 240 < 120 ? 0.12m : -0.10m;
            var wave = (decimal)Math.Sin(i / 11d) * 0.35m;
            var close = Math.Max(10m, previousClose + trend + wave);
            var high = Math.Max(previousClose, close) + 0.30m;
            var low = Math.Min(previousClose, close) - 0.30m;
            candles.Add(new CandleData
            {
                OpenTime = time.AddMinutes(i * 15),
                Open = previousClose,
                High = high,
                Low = low,
                Close = close,
                Volume = 1_000m + i % 50 * 10m
            });
            previousClose = close;
        }

        return candles;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class PeriodicStrategy(int entryEvery, int holdBars) : IStrategy
    {
        private int _entryBar;
        private static readonly DateTime Epoch = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public string Name => $"Periodic {entryEvery}/{holdBars}";
        public string Description => "Estrategia determinista para pruebas internas";

        public TradeSignal Evaluate(IReadOnlyList<CandleData> candles, SignalType? currentPosition)
        {
            var bar = (int)((candles[^1].OpenTime - Epoch).TotalMinutes / 15d);
            if (currentPosition is null && bar % entryEvery == 0)
            {
                _entryBar = bar;
                return new TradeSignal { Signal = SignalType.Long };
            }

            if (currentPosition == SignalType.Long && bar - _entryBar >= holdBars)
                return new TradeSignal { Signal = SignalType.CloseLong };

            return new TradeSignal { Signal = SignalType.None };
        }
    }
}
