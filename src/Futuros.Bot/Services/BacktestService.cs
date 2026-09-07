using System.Globalization;
using Futuros.Bot.Models;
using Futuros.Bot.Strategies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Services;

/// <summary>
/// Simulador determinista de una posición a la vez. Modela margen, apalancamiento,
/// comisión, slippage, tamaño por riesgo y curva mark-to-market.
/// </summary>
public class BacktestService
{
    private readonly ILogger<BacktestService> _logger;
    private readonly BacktestOptions _defaults;

    public BacktestService(IConfiguration config, ILogger<BacktestService> logger)
    {
        _logger = logger;
        _defaults = new BacktestOptions
        {
            StopLossPercent = GetDecimal(config, "RiskManagement:StopLossPercent", 8m),
            TakeProfitPercent = GetDecimal(config, "RiskManagement:TakeProfitPercent", 15m),
            TrailingStopPercent = GetDecimal(config, "RiskManagement:TrailingStopPercent", 4m),
            TrailingActivationPercent = GetDecimal(config, "RiskManagement:TrailingActivationPercent", 8m),
            Leverage = GetInt(config, "Binance:Leverage", 10),
            FeePercentPerSide = GetDecimal(config, "RiskManagement:FeePercent", 0.04m),
            SlippagePercentPerSide = GetDecimal(config, "Backtest:SlippagePercentPerSide", 0.03m),
            RiskPerTradePercent = GetDecimal(config, "Backtest:RiskPerTradePercent", 1m),
            MaxPositionMarginPercent = GetDecimal(config, "Backtest:MaxPositionMarginPercent", 25m),
            WarmupCandles = GetInt(config, "Backtest:WarmupCandles", 210),
            IndicatorLookbackCandles = GetInt(config, "Backtest:IndicatorLookbackCandles", 600),
            MinimumTrades = GetInt(config, "Backtest:MinimumTrades", 5)
        }.Validate();
    }

    public BacktestOptions CreateOptions(decimal initialBalance) =>
        (_defaults with { InitialBalance = initialBalance }).Validate();

    public BacktestResult RunBacktest(
        IStrategy strategy,
        IReadOnlyList<CandleData> candles,
        decimal initialBalance) =>
        RunBacktest(strategy, candles, CreateOptions(initialBalance));

    // Compatibilidad con los comandos existentes y perfiles históricos.
    public BacktestResult RunBacktestWithParams(
        IStrategy strategy,
        IReadOnlyList<CandleData> candles,
        decimal initialBalance,
        decimal sl,
        decimal tp,
        decimal trailStop,
        decimal trailActivation,
        int leverage,
        decimal? feeOverride = null)
    {
        var options = CreateOptions(initialBalance) with
        {
            StopLossPercent = sl,
            TakeProfitPercent = tp,
            TrailingStopPercent = trailStop,
            TrailingActivationPercent = trailActivation,
            Leverage = leverage,
            FeePercentPerSide = feeOverride ?? _defaults.FeePercentPerSide
        };

        return RunBacktest(strategy, candles, options);
    }

    public BacktestResult RunBacktest(
        IStrategy strategy,
        IReadOnlyList<CandleData> candles,
        BacktestOptions options)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        ArgumentNullException.ThrowIfNull(candles);
        options.Validate();

        var orderedCandles = candles
            .Where(IsValidCandle)
            .GroupBy(c => c.OpenTime)
            .Select(g => g.Last())
            .OrderBy(c => c.OpenTime)
            .ToList();

        var result = new BacktestResult
        {
            StrategyName = strategy.Name,
            InitialBalance = options.InitialBalance,
            FinalBalance = options.InitialBalance
        };

        if (orderedCandles.Count <= options.WarmupCandles)
        {
            _logger.LogDebug(
                "Backtest {Strategy} omitido: {Count} velas, mínimo {Minimum}",
                strategy.Name,
                orderedCandles.Count,
                options.WarmupCandles + 1);
            return result;
        }

        decimal balance = options.InitialBalance;
        decimal peakEquity = options.InitialBalance;
        DateTime peakTime = orderedCandles[options.WarmupCandles].OpenTime;
        TimeSpan maxDrawdownDuration = TimeSpan.Zero;
        SignalType? currentPosition = null;
        decimal entryPrice = 0;
        DateTime entryTime = default;
        decimal peakPnlPercent = 0;
        decimal positionMargin = 0;
        int entryIndex = -1;
        int eligibleBars = 0;
        int exposedBars = 0;

        var roundTripCostPercent =
            (options.FeePercentPerSide + options.SlippagePercentPerSide) * 2m * options.Leverage;

        for (var i = options.WarmupCandles; i < orderedCandles.Count; i++)
        {
            var candle = orderedCandles[i];
            var tradingStarted = options.StartTradingAt is null || candle.OpenTime >= options.StartTradingAt.Value;
            var tradingEnded = options.StopTradingAt is not null && candle.OpenTime >= options.StopTradingAt.Value;

            if (tradingStarted && !tradingEnded)
                eligibleBars++;

            if (currentPosition is not null)
            {
                exposedBars++;
                var closePnl = CalculateLeveragedPnl(currentPosition.Value, entryPrice, candle.Close, options.Leverage);
                var fill = PaperExecution.Evaluate(candle, entryTime, entryPrice, currentPosition.Value,
                    options.Leverage, peakPnlPercent, options.StopLossPercent, options.TakeProfitPercent,
                    options.TrailingStopPercent, options.TrailingActivationPercent);
                peakPnlPercent = fill.Peak;
                var shouldClose = fill.Reason is not null;
                var exitReason = fill.Reason ?? string.Empty;
                var exitGrossPnl = fill.Gross;
                var exitPrice = fill.Price ?? candle.Close;
                if (!shouldClose && tradingEnded)
                {
                    shouldClose = true;
                    exitReason = "Fin de ventana";
                }

                if (shouldClose)
                {
                    CompleteTrade(
                        result,
                        currentPosition.Value,
                        entryPrice,
                        exitPrice,
                        entryTime,
                        candle.OpenTime,
                        entryIndex,
                        i,
                        positionMargin,
                        options.Leverage,
                        exitGrossPnl,
                        roundTripCostPercent,
                        exitReason,
                        ref balance);

                    currentPosition = null;
                    entryPrice = 0;
                    entryTime = default;
                    entryIndex = -1;
                    peakPnlPercent = 0;
                    positionMargin = 0;
                    AddEquityPoint(result, candle.OpenTime, balance, balance, ref peakEquity, ref peakTime, ref maxDrawdownDuration);

                    if (balance <= 0 || tradingEnded)
                        break;

                    // No reentrada en la misma vela en que ocurrió una salida.
                    continue;
                }

                var markedPnl = closePnl - roundTripCostPercent;
                var markedEquity = Math.Max(0, balance + positionMargin * markedPnl / 100m);
                AddEquityPoint(result, candle.OpenTime, balance, markedEquity, ref peakEquity, ref peakTime, ref maxDrawdownDuration);
            }
            else
            {
                AddEquityPoint(result, candle.OpenTime, balance, balance, ref peakEquity, ref peakTime, ref maxDrawdownDuration);
            }

            if (!tradingStarted || tradingEnded || balance <= 0)
                continue;

            var windowStart = Math.Max(0, i + 1 - options.IndicatorLookbackCandles);
            var window = orderedCandles.GetRange(windowStart, i - windowStart + 1);
            var signal = strategy.Evaluate(window, currentPosition);

            if (currentPosition is not null)
            {
                var closesCurrentPosition =
                    (currentPosition == SignalType.Long && signal.Signal == SignalType.CloseLong) ||
                    (currentPosition == SignalType.Short && signal.Signal == SignalType.CloseShort);
                if (!closesCurrentPosition)
                    continue;

                var grossPnl = CalculateLeveragedPnl(
                    currentPosition.Value,
                    entryPrice,
                    candle.Close,
                    options.Leverage);
                CompleteTrade(
                    result,
                    currentPosition.Value,
                    entryPrice,
                    candle.Close,
                    entryTime,
                    candle.OpenTime,
                    entryIndex,
                    i,
                    positionMargin,
                    options.Leverage,
                    grossPnl,
                    roundTripCostPercent,
                    "Signal",
                    ref balance);

                currentPosition = null;
                entryPrice = 0;
                entryTime = default;
                entryIndex = -1;
                peakPnlPercent = 0;
                positionMargin = 0;
                AddEquityPoint(result, candle.OpenTime, balance, balance, ref peakEquity, ref peakTime, ref maxDrawdownDuration);
                continue;
            }

            if (signal.Signal is not (SignalType.Long or SignalType.Short))
                continue;

            positionMargin = CalculatePositionMargin(balance, options, roundTripCostPercent);
            if (positionMargin <= 0)
                continue;

            currentPosition = signal.Signal;
            entryPrice = candle.Close;
            entryTime = candle.OpenTime;
            entryIndex = i;
            peakPnlPercent = 0;
        }

        if (currentPosition is not null && balance > 0)
        {
            var lastCandle = orderedCandles[^1];
            var grossPnl = CalculateLeveragedPnl(currentPosition.Value, entryPrice, lastCandle.Close, options.Leverage);
            CompleteTrade(
                result,
                currentPosition.Value,
                entryPrice,
                lastCandle.Close,
                entryTime,
                lastCandle.OpenTime,
                entryIndex,
                orderedCandles.Count - 1,
                positionMargin,
                options.Leverage,
                grossPnl,
                roundTripCostPercent,
                "Fin backtest",
                ref balance);
            AddEquityPoint(result, lastCandle.OpenTime, balance, balance, ref peakEquity, ref peakTime, ref maxDrawdownDuration);
        }

        result.FinalBalance = balance;
        result.MaxDrawdown = result.EquityCurve.Count == 0
            ? 0
            : result.EquityCurve.Max(p => p.DrawdownPercent);
        result.MaxDrawdownDuration = maxDrawdownDuration;
        result.ExposurePercent = eligibleBars == 0 ? 0 : (decimal)exposedBars / eligibleBars * 100m;
        (result.SharpeRatio, result.SortinoRatio) = CalculateRiskAdjustedRatios(result);
        return result;
    }

    private static void CompleteTrade(
        BacktestResult result,
        SignalType direction,
        decimal entryPrice,
        decimal exitPrice,
        DateTime entryTime,
        DateTime exitTime,
        int entryIndex,
        int exitIndex,
        decimal positionMargin,
        int leverage,
        decimal grossPnlPercent,
        decimal roundTripCostPercent,
        string exitReason,
        ref decimal balance)
    {
        var netPnlPercent = grossPnlPercent - roundTripCostPercent;
        var rawPnl = positionMargin * netPnlPercent / 100m;
        var pnlAbsolute = Math.Max(-balance, rawPnl);
        var costAbsolute = positionMargin * roundTripCostPercent / 100m;
        balance = Math.Max(0, balance + pnlAbsolute);

        result.TotalCosts += costAbsolute;
        result.Trades.Add(new TradeRecord
        {
            EntryTime = entryTime,
            ExitTime = exitTime,
            Direction = direction,
            EntryPrice = entryPrice,
            ExitPrice = exitPrice,
            GrossPnlPercent = grossPnlPercent,
            CostPercent = roundTripCostPercent,
            PnlPercent = netPnlPercent,
            PnlAbsolute = pnlAbsolute,
            PositionMargin = positionMargin,
            NotionalValue = positionMargin * leverage,
            BarsHeld = Math.Max(1, exitIndex - entryIndex),
            ExitReason = exitReason
        });
    }

    private static decimal CalculatePositionMargin(
        decimal balance,
        BacktestOptions options,
        decimal roundTripCostPercent)
    {
        var riskBudget = balance * options.RiskPerTradePercent / 100m;
        var lossPercentAtStop = options.StopLossPercent + roundTripCostPercent;
        var marginByRisk = lossPercentAtStop <= 0
            ? 0
            : riskBudget / (lossPercentAtStop / 100m);
        var marginCap = balance * options.MaxPositionMarginPercent / 100m;
        return Math.Max(0, Math.Min(marginByRisk, marginCap));
    }

    private static decimal CalculateLeveragedPnl(
        SignalType direction,
        decimal entryPrice,
        decimal price,
        int leverage) => direction == SignalType.Long
            ? (price - entryPrice) / entryPrice * 100m * leverage
            : (entryPrice - price) / entryPrice * 100m * leverage;

    private static decimal PriceAtPnl(
        SignalType direction,
        decimal entryPrice,
        decimal pnlPercent,
        int leverage)
    {
        var move = pnlPercent / 100m / leverage;
        return direction == SignalType.Long
            ? entryPrice * (1m + move)
            : entryPrice * (1m - move);
    }

    private static void AddEquityPoint(
        BacktestResult result,
        DateTime time,
        decimal balance,
        decimal equity,
        ref decimal peakEquity,
        ref DateTime peakTime,
        ref TimeSpan maxDrawdownDuration)
    {
        if (equity >= peakEquity)
        {
            peakEquity = equity;
            peakTime = time;
        }

        var drawdown = peakEquity <= 0 ? 0 : (peakEquity - equity) / peakEquity * 100m;
        if (drawdown > 0)
            maxDrawdownDuration = Max(maxDrawdownDuration, time - peakTime);

        var point = new EquityPoint(time, balance, equity, drawdown);
        if (result.EquityCurve.Count > 0 && result.EquityCurve[^1].Time == time)
            result.EquityCurve[^1] = point;
        else
            result.EquityCurve.Add(point);
    }

    private static (decimal Sharpe, decimal Sortino) CalculateRiskAdjustedRatios(BacktestResult result)
    {
        var dailyEquity = result.EquityCurve
            .GroupBy(p => p.Time.Date)
            .OrderBy(g => g.Key)
            .Select(g => g.Last().Equity)
            .ToList();

        var returns = new List<decimal>();
        for (var i = 1; i < dailyEquity.Count; i++)
        {
            if (dailyEquity[i - 1] > 0)
                returns.Add((dailyEquity[i] - dailyEquity[i - 1]) / dailyEquity[i - 1]);
        }

        if (returns.Count < 2)
            returns = result.Trades.Select(t => t.PnlPercent / 100m).ToList();
        if (returns.Count < 2)
            return (0, 0);

        var average = returns.Average();
        var variance = returns.Sum(r => (r - average) * (r - average)) / (returns.Count - 1);
        var deviation = (decimal)Math.Sqrt((double)variance);
        var annualizer = dailyEquity.Count > 2 ? (decimal)Math.Sqrt(365) : 1m;
        var sharpe = deviation == 0 ? 0 : average / deviation * annualizer;

        var downside = returns.Where(r => r < 0).ToList();
        var downsideDeviation = downside.Count == 0
            ? 0
            : (decimal)Math.Sqrt((double)(downside.Sum(r => r * r) / downside.Count));
        var sortino = downsideDeviation == 0 ? 0 : average / downsideDeviation * annualizer;
        return (sharpe, sortino);
    }

    private static bool IsValidCandle(CandleData candle) =>
        candle.OpenTime != default &&
        candle.Open > 0 &&
        candle.High > 0 &&
        candle.Low > 0 &&
        candle.Close > 0 &&
        candle.High >= candle.Low;

    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left >= right ? left : right;

    private static int GetInt(IConfiguration config, string key, int fallback) =>
        int.TryParse(config[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;

    private static decimal GetDecimal(IConfiguration config, string key, decimal fallback)
    {
        var raw = config[key];
        return decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ||
               decimal.TryParse(raw, NumberStyles.Number, CultureInfo.CurrentCulture, out value)
            ? value
            : fallback;
    }
}
