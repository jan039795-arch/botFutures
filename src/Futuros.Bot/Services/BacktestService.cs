using Futuros.Bot.Models;
using Futuros.Bot.Strategies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Services;

public class BacktestService
{
    private readonly ILogger<BacktestService> _logger;
    private readonly decimal _stopLossPercent;
    private readonly decimal _takeProfitPercent;
    private readonly decimal _trailingStopPercent;
    private readonly decimal _trailingActivationPercent;
    private readonly int _leverage;
    private readonly decimal _feePercent; // Comisión por trade (entrada + salida)

    public BacktestService(IConfiguration config, ILogger<BacktestService> logger)
    {
        _logger = logger;
        _stopLossPercent = decimal.Parse(config["RiskManagement:StopLossPercent"] ?? "5.0");
        _takeProfitPercent = decimal.Parse(config["RiskManagement:TakeProfitPercent"] ?? "10.0");
        _trailingStopPercent = decimal.Parse(config["RiskManagement:TrailingStopPercent"] ?? "3.0");
        _trailingActivationPercent = decimal.Parse(config["RiskManagement:TrailingActivationPercent"] ?? "5.0");
        _leverage = int.Parse(config["Binance:Leverage"] ?? "20");
        _feePercent = decimal.Parse(config["RiskManagement:FeePercent"] ?? "0.04");
    }

    public BacktestResult RunBacktest(IStrategy strategy, IReadOnlyList<CandleData> candles, decimal initialBalance)
    {
        return RunBacktestWithParams(strategy, candles, initialBalance,
            _stopLossPercent, _takeProfitPercent, _trailingStopPercent, _trailingActivationPercent, _leverage);
    }

    public BacktestResult RunBacktestWithParams(IStrategy strategy, IReadOnlyList<CandleData> candles,
        decimal initialBalance, decimal sl, decimal tp, decimal trailStop, decimal trailActivation, int leverage,
        decimal? feeOverride = null)
    {
        // Fee total por round-trip (entrada + salida) como porcentaje del margen
        // 0.04% * 2 lados * leverage = costo real sobre margen
        decimal fee = (feeOverride ?? _feePercent) * 2 * leverage / 100; // ej: 0.04% * 2 * 10 = 0.8% del margen por trade
        var result = new BacktestResult
        {
            StrategyName = strategy.Name,
            InitialBalance = initialBalance
        };

        decimal balance = initialBalance;
        decimal peakBalance = initialBalance;
        decimal maxDrawdown = 0;
        SignalType? currentPosition = null;
        decimal entryPrice = 0;
        DateTime entryTime = default;
        decimal peakPnl = 0; // Para trailing stop
        var pnlList = new List<decimal>();

        int warmup = 60;

        for (int i = warmup; i < candles.Count; i++)
        {
            var window = candles.Take(i + 1).ToList();
            var candle = candles[i];

            if (currentPosition != null && entryPrice > 0)
            {
                decimal pnlPercent = currentPosition == SignalType.Long
                    ? (candle.Close - entryPrice) / entryPrice * 100 * leverage
                    : (entryPrice - candle.Close) / entryPrice * 100 * leverage;

                // Intra-candle worst/best
                decimal worstCase = currentPosition == SignalType.Long
                    ? (candle.Low - entryPrice) / entryPrice * 100 * leverage
                    : (entryPrice - candle.High) / entryPrice * 100 * leverage;

                decimal bestCase = currentPosition == SignalType.Long
                    ? (candle.High - entryPrice) / entryPrice * 100 * leverage
                    : (entryPrice - candle.Low) / entryPrice * 100 * leverage;

                // Actualizar peak PnL para trailing stop
                if (bestCase > peakPnl) peakPnl = bestCase;

                string exitReason = "";
                decimal exitPnl = 0;
                decimal exitPrice = 0;
                bool shouldClose = false;

                // 1. Stop Loss
                if (worstCase <= -sl)
                {
                    exitPnl = -sl;
                    exitReason = "Stop Loss";
                    exitPrice = currentPosition == SignalType.Long
                        ? entryPrice * (1 - sl / 100 / leverage)
                        : entryPrice * (1 + sl / 100 / leverage);
                    shouldClose = true;
                }
                // 2. Trailing Stop: si ya se activó (pnl alcanzó activación) y ahora retrocedió
                else if (trailStop > 0 && peakPnl >= trailActivation && pnlPercent <= peakPnl - trailStop)
                {
                    exitPnl = peakPnl - trailStop;
                    exitReason = $"Trailing Stop (peak:{peakPnl:F1}%)";
                    exitPrice = candle.Close;
                    shouldClose = true;
                }
                // 3. Take Profit
                else if (bestCase >= tp)
                {
                    exitPnl = tp;
                    exitReason = "Take Profit";
                    exitPrice = currentPosition == SignalType.Long
                        ? entryPrice * (1 + tp / 100 / leverage)
                        : entryPrice * (1 - tp / 100 / leverage);
                    shouldClose = true;
                }

                if (shouldClose)
                {
                    exitPnl -= fee * 100; // Descontar comisiones
                    decimal pnlAbsolute = balance * (exitPnl / 100);
                    balance += pnlAbsolute;
                    pnlList.Add(exitPnl);

                    result.Trades.Add(new TradeRecord
                    {
                        EntryTime = entryTime,
                        ExitTime = candle.OpenTime,
                        Direction = currentPosition.Value,
                        EntryPrice = entryPrice,
                        ExitPrice = exitPrice,
                        PnlPercent = exitPnl,
                        PnlAbsolute = pnlAbsolute,
                        ExitReason = exitReason
                    });

                    currentPosition = null;
                    entryPrice = 0;
                    peakPnl = 0;

                    if (balance > peakBalance) peakBalance = balance;
                    decimal dd = peakBalance > 0 ? (peakBalance - balance) / peakBalance * 100 : 0;
                    if (dd > maxDrawdown) maxDrawdown = dd;

                    continue;
                }
            }

            var signal = strategy.Evaluate(window, currentPosition);

            if (signal.Signal == SignalType.None)
                continue;

            // Cerrar posición
            if (signal.Signal == SignalType.CloseLong || signal.Signal == SignalType.CloseShort)
            {
                if (currentPosition != null)
                {
                    decimal pnlPercent = currentPosition == SignalType.Long
                        ? (candle.Close - entryPrice) / entryPrice * 100 * leverage
                        : (entryPrice - candle.Close) / entryPrice * 100 * leverage;
                    pnlPercent -= fee * 100; // Comisiones

                    decimal pnlAbsolute = balance * (pnlPercent / 100);
                    balance += pnlAbsolute;
                    pnlList.Add(pnlPercent);

                    result.Trades.Add(new TradeRecord
                    {
                        EntryTime = entryTime,
                        ExitTime = candle.OpenTime,
                        Direction = currentPosition.Value,
                        EntryPrice = entryPrice,
                        ExitPrice = candle.Close,
                        PnlPercent = pnlPercent,
                        PnlAbsolute = pnlAbsolute,
                        ExitReason = "Signal"
                    });

                    currentPosition = null;
                    entryPrice = 0;
                    peakPnl = 0;

                    if (balance > peakBalance) peakBalance = balance;
                    decimal dd = peakBalance > 0 ? (peakBalance - balance) / peakBalance * 100 : 0;
                    if (dd > maxDrawdown) maxDrawdown = dd;
                }
                continue;
            }

            // Abrir posición
            if (currentPosition == null && (signal.Signal == SignalType.Long || signal.Signal == SignalType.Short))
            {
                currentPosition = signal.Signal;
                entryPrice = candle.Close;
                entryTime = candle.OpenTime;
                peakPnl = 0;
            }
        }

        // Cerrar al final
        if (currentPosition != null)
        {
            var lastCandle = candles[^1];
            decimal pnlPercent = currentPosition == SignalType.Long
                ? (lastCandle.Close - entryPrice) / entryPrice * 100 * leverage
                : (entryPrice - lastCandle.Close) / entryPrice * 100 * leverage;
            pnlPercent -= fee * 100; // Comisiones

            decimal pnlAbsolute = balance * (pnlPercent / 100);
            balance += pnlAbsolute;
            pnlList.Add(pnlPercent);

            result.Trades.Add(new TradeRecord
            {
                EntryTime = entryTime,
                ExitTime = lastCandle.OpenTime,
                Direction = currentPosition.Value,
                EntryPrice = entryPrice,
                ExitPrice = lastCandle.Close,
                PnlPercent = pnlPercent,
                PnlAbsolute = pnlAbsolute,
                ExitReason = "Fin backtest"
            });
        }

        result.FinalBalance = balance;
        result.MaxDrawdown = maxDrawdown;
        result.SharpeRatio = CalculateSharpe(pnlList);

        return result;
    }

    private static decimal CalculateSharpe(List<decimal> returns)
    {
        if (returns.Count < 2) return 0;
        var avg = returns.Average();
        var stdDev = (decimal)Math.Sqrt(returns.Select(r => (double)((r - avg) * (r - avg))).Average());
        return stdDev == 0 ? 0 : avg / stdDev * (decimal)Math.Sqrt(252);
    }
}
