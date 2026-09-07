using Futuros.Bot.Models;
using Futuros.Bot.Services;
using Futuros.Bot.Strategies;

namespace Futuros.Bot.Backtesting;

public sealed record PortfolioBacktestLeg(
    string Symbol,
    IStrategy Strategy,
    IReadOnlyList<CandleData> Candles,
    BacktestOptions BaseOptions);

public sealed record PortfolioRiskLegResult(
    string Symbol,
    string Strategy,
    decimal ReturnPercent,
    decimal ProfitFactor,
    decimal MaxDrawdown,
    int Trades);

public sealed record PortfolioRiskSweepResult(
    decimal RequestedRiskPerTradePercent,
    decimal EffectiveStopRiskPercent,
    decimal TotalReturnPercent,
    decimal ProfitFactor,
    decimal MaxDrawdown,
    decimal ReturnToDrawdown,
    decimal WorstLegReturnPercent,
    int TotalTrades,
    int MaximumConcurrentPositions,
    decimal Score,
    IReadOnlyList<PortfolioRiskLegResult> Legs);

/// <summary>
/// Evalúa una cartera con un compartimento de capital por símbolo. Cada posición
/// puede usar como máximo su compartimento, por lo que N posiciones nunca consumen
/// más de 100% del margen total. El riesgo solicitado se convierte a su equivalente
/// sobre cada compartimento y queda limitado por el margen realmente disponible.
/// </summary>
public sealed class PortfolioRiskSweepService
{
    private readonly BacktestService _backtester;

    public PortfolioRiskSweepService(BacktestService backtester) => _backtester = backtester;

    public IReadOnlyList<PortfolioRiskSweepResult> Run(
        IReadOnlyList<PortfolioBacktestLeg> legs,
        IReadOnlyList<decimal> requestedRiskLevels,
        decimal initialBalance)
    {
        if (legs.Count == 0) throw new ArgumentException("La cartera no tiene estrategias activas.", nameof(legs));
        if (requestedRiskLevels.Count == 0) throw new ArgumentException("No hay niveles de riesgo.", nameof(requestedRiskLevels));
        if (initialBalance <= 0) throw new ArgumentOutOfRangeException(nameof(initialBalance));

        var results = new List<PortfolioRiskSweepResult>();
        foreach (var requestedRisk in requestedRiskLevels)
        {
            if (requestedRisk <= 0) throw new ArgumentOutOfRangeException(nameof(requestedRiskLevels));

            var legResults = new List<(PortfolioBacktestLeg Leg, BacktestResult Result, decimal EffectiveRisk)>();
            foreach (var leg in legs)
            {
                // Cada leg contiene 1/N del capital. Multiplicar el objetivo por N
                // conserva el riesgo solicitado como porcentaje de la cuenta total.
                var options = leg.BaseOptions with
                {
                    RiskPerTradePercent = Math.Min(100m, requestedRisk * legs.Count),
                    MaxPositionMarginPercent = 100m
                };
                var result = _backtester.RunBacktest(leg.Strategy, leg.Candles, options);
                var roundTripCost =
                    (options.FeePercentPerSide + options.SlippagePercentPerSide) * 2m * options.Leverage;
                var maximumLossOnLeg = options.InitialBalance *
                    Math.Min(100m, options.RiskPerTradePercent / (options.StopLossPercent + roundTripCost) * 100m) /
                    100m * (options.StopLossPercent + roundTripCost) / 100m;
                var effectiveAccountRisk = maximumLossOnLeg / initialBalance * 100m;
                legResults.Add((leg, result, effectiveAccountRisk));
            }

            var finalBalance = legResults.Sum(item => item.Result.FinalBalance);
            var totalReturn = (finalBalance - initialBalance) / initialBalance * 100m;
            var maxDrawdown = CalculateCombinedDrawdown(legResults.Select(item => item.Result).ToList());
            var grossProfit = legResults.Sum(item => item.Result.GrossProfit);
            var grossLoss = legResults.Sum(item => item.Result.GrossLoss);
            var profitFactor = grossLoss == 0 ? (grossProfit > 0 ? 99m : 0m) : grossProfit / grossLoss;
            var worstLeg = legResults.Min(item => item.Result.TotalPnlPercent);
            var returnToDrawdown = maxDrawdown <= 0
                ? (totalReturn > 0 ? 99m : 0m)
                : totalReturn / maxDrawdown;
            var score = totalReturn - maxDrawdown * 0.75m +
                Math.Clamp(profitFactor - 1m, -2m, 2m) * 2m;

            results.Add(new PortfolioRiskSweepResult(
                requestedRisk,
                legResults.Sum(item => item.EffectiveRisk),
                totalReturn,
                profitFactor,
                maxDrawdown,
                returnToDrawdown,
                worstLeg,
                legResults.Sum(item => item.Result.TotalTrades),
                CalculateMaximumConcurrency(legResults.Select(item => item.Result).ToList()),
                score,
                legResults.Select(item => new PortfolioRiskLegResult(
                    item.Leg.Symbol,
                    item.Leg.Strategy.Name,
                    item.Result.TotalPnlPercent,
                    item.Result.ProfitFactor,
                    item.Result.MaxDrawdown,
                    item.Result.TotalTrades)).ToList()));
        }

        return results;
    }

    private static decimal CalculateCombinedDrawdown(IReadOnlyList<BacktestResult> results)
    {
        var timeline = results
            .SelectMany(result => result.EquityCurve.Select(point => point.Time))
            .Distinct()
            .OrderBy(time => time)
            .ToList();
        if (timeline.Count == 0) return 0;

        var positions = new int[results.Count];
        var equities = results.Select(result => result.InitialBalance).ToArray();
        var peak = equities.Sum();
        var maximumDrawdown = 0m;

        foreach (var time in timeline)
        {
            for (var i = 0; i < results.Count; i++)
            {
                var curve = results[i].EquityCurve;
                while (positions[i] < curve.Count && curve[positions[i]].Time <= time)
                {
                    equities[i] = curve[positions[i]].Equity;
                    positions[i]++;
                }
            }

            var equity = equities.Sum();
            peak = Math.Max(peak, equity);
            var drawdown = peak <= 0 ? 0 : (peak - equity) / peak * 100m;
            maximumDrawdown = Math.Max(maximumDrawdown, drawdown);
        }

        return maximumDrawdown;
    }

    private static int CalculateMaximumConcurrency(IReadOnlyList<BacktestResult> results)
    {
        var events = results
            .SelectMany(result => result.Trades.SelectMany(trade => new[]
            {
                (Time: trade.EntryTime, Delta: 1),
                (Time: trade.ExitTime, Delta: -1)
            }))
            .OrderBy(item => item.Time)
            .ThenBy(item => item.Delta)
            .ToList();

        var open = 0;
        var maximum = 0;
        foreach (var item in events)
        {
            open = Math.Max(0, open + item.Delta);
            maximum = Math.Max(maximum, open);
        }

        return maximum;
    }
}
