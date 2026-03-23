using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Services;

/// <summary>
/// Escribe un log CSV detallado de cada operación (entrada/salida) con razones y PnL.
/// El archivo se puede abrir en Excel para análisis posterior.
/// </summary>
public class TradeJournal
{
    private readonly string _filePath;
    private readonly ILogger<TradingBot> _logger;
    private readonly object _lock = new();

    public TradeJournal(string dataDir, ILogger<TradingBot> logger)
    {
        _logger = logger;
        Directory.CreateDirectory(dataDir);
        _filePath = Path.Combine(dataDir, "trade_journal.csv");

        if (!File.Exists(_filePath))
        {
            File.WriteAllText(_filePath,
                "Timestamp,Type,Symbol,Direction,Price,Quantity,Margin,PnL%,PnL$,Balance,Reason,Strategy,SL%,Duration\n");
        }
    }

    public void LogEntry(string symbol, string direction, decimal price, decimal quantity,
        decimal margin, decimal balance, string reason, string strategy, decimal dynamicSL)
    {
        var line = string.Format(CultureInfo.InvariantCulture,
            "{0},ENTRY,{1},{2},{3:F6},{4:F6},{5:F2},,,,{6},{7},{8:F1},",
            DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
            symbol, direction, price, quantity, margin, reason, strategy, dynamicSL);

        WriteLine(line);
    }

    public void LogExit(string symbol, string direction, decimal entryPrice, decimal exitPrice,
        decimal quantity, decimal pnlPercent, decimal pnlUsd, decimal balance,
        string reason, string strategy, DateTime entryTime)
    {
        var duration = DateTime.UtcNow - entryTime;
        var durationStr = duration.TotalHours >= 1
            ? $"{duration.TotalHours:F1}h"
            : $"{duration.TotalMinutes:F0}m";

        var line = string.Format(CultureInfo.InvariantCulture,
            "{0},EXIT,{1},{2},{3:F6},{4:F6},,{5:F2},{6:F2},{7:F2},{8},{9},,{10}",
            DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
            symbol, direction, exitPrice, quantity, pnlPercent, pnlUsd, balance,
            reason, strategy, durationStr);

        WriteLine(line);
    }

    public void LogSummary(decimal initialBalance, decimal finalBalance, int wins, int totalTrades,
        decimal maxDrawdown, List<PaperTrade> trades)
    {
        var lines = new List<string>
        {
            "",
            $"# RESUMEN DE SESION - {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC",
            $"# Balance: ${initialBalance:F2} -> ${finalBalance:F2} ({(finalBalance - initialBalance) / initialBalance * 100:+0.00;-0.00}%)",
            $"# Trades: {totalTrades} | Ganados: {wins} | Perdidos: {totalTrades - wins} | Win Rate: {(totalTrades > 0 ? (decimal)wins / totalTrades * 100 : 0):F1}%",
            $"# Max Drawdown: {maxDrawdown:F2}%",
            ""
        };

        if (trades.Count > 0)
        {
            var avgWin = trades.Where(t => t.PnlAbsolute > 0).Select(t => t.PnlPercent).DefaultIfEmpty(0).Average();
            var avgLoss = trades.Where(t => t.PnlAbsolute <= 0).Select(t => t.PnlPercent).DefaultIfEmpty(0).Average();
            var bestTrade = trades.OrderByDescending(t => t.PnlPercent).First();
            var worstTrade = trades.OrderBy(t => t.PnlPercent).First();

            lines.Add($"# Avg Win: {avgWin:F2}% | Avg Loss: {avgLoss:F2}%");
            lines.Add($"# Mejor trade: {bestTrade.Symbol} {bestTrade.Direction} {bestTrade.PnlPercent:+0.00}% (${bestTrade.PnlAbsolute:F2})");
            lines.Add($"# Peor trade: {worstTrade.Symbol} {worstTrade.Direction} {worstTrade.PnlPercent:+0.00;-0.00}% (${worstTrade.PnlAbsolute:F2})");

            // Desglose por symbol
            var bySymbol = trades.GroupBy(t => t.Symbol);
            lines.Add("#");
            lines.Add("# PnL por Symbol:");
            foreach (var g in bySymbol)
            {
                var symbolPnl = g.Sum(t => t.PnlAbsolute);
                var symbolWins = g.Count(t => t.PnlAbsolute > 0);
                lines.Add($"#   {g.Key}: ${symbolPnl:F2} ({symbolWins}/{g.Count()} wins)");
            }
        }

        lines.Add("");

        lock (_lock)
        {
            File.AppendAllLines(_filePath, lines);
        }

        _logger.LogInformation("Trade journal guardado en: {Path}", _filePath);
    }

    private void WriteLine(string line)
    {
        lock (_lock)
        {
            File.AppendAllText(_filePath, line + "\n");
        }
    }
}
