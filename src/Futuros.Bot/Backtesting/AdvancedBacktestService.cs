using System.Collections.Concurrent;
using Futuros.Bot.Models;
using Futuros.Bot.Services;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Backtesting;

public sealed record OptimizationResult(
    StrategyCandidate Candidate,
    BacktestProfile Profile,
    BacktestResult Result,
    decimal Score);

public sealed record WalkForwardFoldResult(
    int Fold,
    DateTime TrainStart,
    DateTime TrainEnd,
    DateTime TestStart,
    DateTime TestEnd,
    string CandidateId,
    string CandidateDescription,
    string ProfileId,
    BacktestResult TrainResult,
    BacktestResult TestResult,
    decimal ProfitFactorDegradationPercent,
    string Verdict);

public sealed class WalkForwardReport
{
    public List<WalkForwardFoldResult> Folds { get; init; } = [];
    public int RobustFolds => Folds.Count(f => f.Verdict == "Robusto");
    public int ModerateFolds => Folds.Count(f => f.Verdict == "Moderado");
    public int OverfitFolds => Folds.Count(f => f.Verdict == "Sobreajuste");
    public decimal AverageOutOfSampleReturn => Folds.Count == 0 ? 0 : Folds.Average(f => f.TestResult.TotalPnlPercent);
    public decimal AverageOutOfSampleProfitFactor => Folds.Count == 0 ? 0 : Folds.Average(f => f.TestResult.ProfitFactor);
    public bool IsRobust => Folds.Count > 0 && RobustFolds >= Math.Ceiling(Folds.Count * 0.6m);
}

/// <summary>
/// Barrido paralelo y validación walk-forward inspirados en BinanceGeminiBot,
/// desacoplados de una estrategia concreta y reutilizables por Futuros.
/// </summary>
public sealed class AdvancedBacktestService
{
    private readonly BacktestService _backtester;
    private readonly ILogger<AdvancedBacktestService> _logger;

    public AdvancedBacktestService(
        BacktestService backtester,
        ILogger<AdvancedBacktestService> logger)
    {
        _backtester = backtester;
        _logger = logger;
    }

    public async Task<IReadOnlyList<OptimizationResult>> RunSweepAsync(
        IReadOnlyList<StrategyCandidate> candidates,
        IReadOnlyList<BacktestProfile> profiles,
        IReadOnlyList<CandleData> candles,
        int maxParallelism = 0,
        CancellationToken cancellationToken = default)
    {
        if (candidates.Count == 0)
            throw new ArgumentException("No hay estrategias para optimizar.", nameof(candidates));
        if (profiles.Count == 0)
            throw new ArgumentException("No hay perfiles de salida para optimizar.", nameof(profiles));

        var combinations = candidates
            .SelectMany(candidate => profiles.Select(profile => (candidate, profile)))
            .ToList();
        var results = new ConcurrentBag<OptimizationResult>();
        var degree = maxParallelism > 0
            ? maxParallelism
            : Math.Clamp(Environment.ProcessorCount, 1, 4);

        await Parallel.ForEachAsync(
            combinations,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = degree,
                CancellationToken = cancellationToken
            },
            (combination, _) =>
            {
                var strategy = combination.candidate.Factory();
                var result = _backtester.RunBacktest(strategy, candles, combination.profile.Options);
                var score = CalculateRankScore(result, combination.profile.Options.MinimumTrades);
                result.RankScore = score;
                results.Add(new OptimizationResult(
                    combination.candidate,
                    combination.profile,
                    result,
                    score));
                return ValueTask.CompletedTask;
            });

        var ranked = results
            .OrderByDescending(r => r.Score)
            .ThenByDescending(r => r.Result.TotalTrades)
            .ToList();

        _logger.LogInformation(
            "Sweep completado: {Runs} simulaciones, mejor score {Score:F3}",
            ranked.Count,
            ranked.FirstOrDefault()?.Score ?? 0);
        return ranked;
    }

    public async Task<WalkForwardReport> RunWalkForwardAsync(
        IReadOnlyList<StrategyCandidate> candidates,
        IReadOnlyList<BacktestProfile> profiles,
        IReadOnlyList<CandleData> candles,
        int folds = 3,
        decimal trainFraction = 0.70m,
        CancellationToken cancellationToken = default)
    {
        if (candidates.Count == 0)
            throw new ArgumentException("No hay estrategias para validar.", nameof(candidates));
        if (profiles.Count == 0)
            throw new ArgumentException("No hay perfiles para validar.", nameof(profiles));

        folds = Math.Clamp(folds, 2, 6);
        trainFraction = Math.Clamp(trainFraction, 0.55m, 0.85m);
        var ordered = candles.OrderBy(c => c.OpenTime).ToList();
        var warmup = profiles.Max(p => p.Options.WarmupCandles);
        var ratio = trainFraction / (1m - trainFraction);
        var testSize = (int)Math.Floor(ordered.Count / (double)(ratio + folds));
        var trainSize = (int)Math.Floor(testSize * (double)ratio);

        if (testSize < 50 || trainSize <= warmup + 20)
            throw new InvalidOperationException(
                $"Datos insuficientes para walk-forward: {ordered.Count} velas. " +
                $"Se requieren al menos {Math.Max(500, warmup * 2)}.");

        var report = new WalkForwardReport();
        for (var fold = 0; fold < folds; fold++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var trainStartIndex = fold * testSize;
            var trainEndIndex = trainStartIndex + trainSize;
            var testStartIndex = trainEndIndex;
            var testEndIndex = Math.Min(ordered.Count, testStartIndex + testSize);
            if (testEndIndex - testStartIndex < 50)
                break;

            var trainData = ordered.GetRange(trainStartIndex, trainEndIndex - trainStartIndex);
            var trainResults = await RunSweepAsync(
                candidates,
                profiles,
                trainData,
                cancellationToken: cancellationToken);
            var best = trainResults.First();

            // Incluye historia previa solo para calentar indicadores; no permite entradas antes del test.
            var lookback = Math.Max(best.Profile.Options.WarmupCandles, best.Profile.Options.IndicatorLookbackCandles);
            var testSliceStart = Math.Max(0, testStartIndex - lookback);
            var testData = ordered.GetRange(testSliceStart, testEndIndex - testSliceStart);
            var testOptions = best.Profile.Options with
            {
                StartTradingAt = ordered[testStartIndex].OpenTime,
                StopTradingAt = null
            };
            var testResult = _backtester.RunBacktest(best.Candidate.Factory(), testData, testOptions);
            testResult.RankScore = CalculateRankScore(testResult, testOptions.MinimumTrades);

            var degradation = CalculateProfitFactorDegradation(
                best.Result.ProfitFactor,
                testResult.ProfitFactor);
            var verdict = ClassifyFold(testResult, degradation, testOptions.MinimumTrades);

            report.Folds.Add(new WalkForwardFoldResult(
                fold + 1,
                trainData[0].OpenTime,
                trainData[^1].OpenTime,
                ordered[testStartIndex].OpenTime,
                ordered[testEndIndex - 1].OpenTime,
                best.Candidate.Id,
                best.Candidate.Description,
                best.Profile.Id,
                best.Result,
                testResult,
                degradation,
                verdict));
        }

        return report;
    }

    public static decimal CalculateRankScore(BacktestResult result, int minimumTrades)
    {
        if (result.FinalBalance <= 0)
            return -999m;
        if (result.TotalTrades < minimumTrades)
            return -500m + result.TotalTrades;

        var sampleFactor = Math.Min(1m, (decimal)result.TotalTrades / Math.Max(minimumTrades * 2, 1));
        var profitFactor = Math.Clamp(result.ProfitFactor, 0m, 5m);
        var sharpe = Math.Clamp(result.SharpeRatio, -5m, 5m);
        var sortino = Math.Clamp(result.SortinoRatio, -5m, 5m);
        var calmar = Math.Clamp(result.CalmarRatio, -5m, 5m);
        var returnComponent = Math.Clamp(result.TotalPnlPercent / 20m, -5m, 5m);
        var drawdownPenalty = Math.Clamp(result.MaxDrawdown / 15m, 0m, 5m);
        var streakPenalty = Math.Min(result.MaxConsecutiveLosses / 5m, 2m);

        var score =
            profitFactor * 1.50m +
            sharpe * 0.75m +
            sortino * 0.35m +
            calmar * 0.75m +
            returnComponent +
            result.WinRate / 100m -
            drawdownPenalty -
            streakPenalty;

        return decimal.Round(score * sampleFactor, 4);
    }

    private static decimal CalculateProfitFactorDegradation(decimal train, decimal test)
    {
        if (train <= 0) return test <= 0 ? 0 : -100;
        return Math.Clamp((train - test) / train * 100m, -999m, 999m);
    }

    private static string ClassifyFold(
        BacktestResult test,
        decimal degradation,
        int minimumTrades)
    {
        if (test.TotalTrades >= minimumTrades &&
            test.TotalPnlPercent > 0 &&
            test.ProfitFactor >= 1m &&
            degradation < 50m)
            return "Robusto";

        if (test.TotalTrades >= Math.Max(2, minimumTrades / 2) &&
            test.ProfitFactor >= 0.90m &&
            degradation < 75m)
            return "Moderado";

        return "Sobreajuste";
    }
}
