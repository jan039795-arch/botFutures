using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Futuros.Bot.Backtesting;

public static class BacktestReportExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static async Task<string> SaveSweepAsync(
        string outputDirectory,
        string symbol,
        string interval,
        IReadOnlyList<OptimizationResult> results,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var safeSymbol = SanitizeFilePart(symbol);
        var prefix = Path.Combine(outputDirectory, $"sweep-{safeSymbol}-{interval}-{stamp}");

        var json = JsonSerializer.Serialize(new
        {
            GeneratedAtUtc = DateTime.UtcNow,
            Symbol = symbol,
            Interval = interval,
            Runs = results.Count,
            Results = results.Select(r => new
            {
                StrategyId = r.Candidate.Id,
                Strategy = r.Candidate.Description,
                Family = r.Candidate.Family,
                Profile = r.Profile.Id,
                r.Score,
                r.Result.TotalTrades,
                r.Result.WinRate,
                r.Result.TotalPnlPercent,
                r.Result.ProfitFactor,
                r.Result.MaxDrawdown,
                r.Result.SharpeRatio,
                r.Result.SortinoRatio,
                r.Result.CalmarRatio,
                r.Result.Expectancy,
                r.Result.ExposurePercent,
                r.Result.TotalCosts,
                r.Result.MaxConsecutiveLosses
            })
        }, JsonOptions);
        await File.WriteAllTextAsync(prefix + ".json", json, cancellationToken);

        if (results.Count > 0)
            await SaveTradesCsvAsync(prefix + "-best-trades.csv", results[0], cancellationToken);

        return prefix + ".json";
    }

    public static async Task<string> SaveWalkForwardAsync(
        string outputDirectory,
        string symbol,
        string interval,
        WalkForwardReport report,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var path = Path.Combine(
            outputDirectory,
            $"walk-forward-{SanitizeFilePart(symbol)}-{interval}-{stamp}.json");

        var json = JsonSerializer.Serialize(new
        {
            GeneratedAtUtc = DateTime.UtcNow,
            Symbol = symbol,
            Interval = interval,
            report.IsRobust,
            report.RobustFolds,
            report.ModerateFolds,
            report.OverfitFolds,
            report.AverageOutOfSampleReturn,
            report.AverageOutOfSampleProfitFactor,
            Folds = report.Folds.Select(f => new
            {
                f.Fold,
                f.TrainStart,
                f.TrainEnd,
                f.TestStart,
                f.TestEnd,
                f.CandidateId,
                f.CandidateDescription,
                f.ProfileId,
                Train = Summarize(f.TrainResult),
                Test = Summarize(f.TestResult),
                f.ProfitFactorDegradationPercent,
                f.Verdict
            })
        }, JsonOptions);

        await File.WriteAllTextAsync(path, json, cancellationToken);
        return path;
    }

    private static object Summarize(Models.BacktestResult result) => new
    {
        result.TotalTrades,
        result.WinRate,
        result.TotalPnlPercent,
        result.ProfitFactor,
        result.MaxDrawdown,
        result.SharpeRatio,
        result.SortinoRatio,
        result.RankScore
    };

    private static async Task SaveTradesCsvAsync(
        string path,
        OptimizationResult best,
        CancellationToken cancellationToken)
    {
        var csv = new StringBuilder();
        csv.AppendLine("strategy_id,profile,entry_time_utc,exit_time_utc,direction,entry_price,exit_price,margin,notional,gross_pnl_pct,cost_pct,net_pnl_pct,pnl_usdt,bars,reason");
        foreach (var trade in best.Result.Trades)
        {
            csv.Append(Escape(best.Candidate.Id)).Append(',')
                .Append(Escape(best.Profile.Id)).Append(',')
                .Append(trade.EntryTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)).Append(',')
                .Append(trade.ExitTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)).Append(',')
                .Append(trade.Direction).Append(',')
                .Append(trade.EntryPrice.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(trade.ExitPrice.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(trade.PositionMargin.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(trade.NotionalValue.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(trade.GrossPnlPercent.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(trade.CostPercent.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(trade.PnlPercent.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(trade.PnlAbsolute.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(trade.BarsHeld).Append(',')
                .Append(Escape(trade.ExitReason))
                .AppendLine();
        }

        await File.WriteAllTextAsync(path, csv.ToString(), cancellationToken);
    }

    private static string Escape(string value) =>
        value.Contains(',') || value.Contains('"') || value.Contains('\n')
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;

    private static string SanitizeFilePart(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Where(c => !invalid.Contains(c)).ToArray());
    }
}
