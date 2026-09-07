using Futuros.Bot.Exchange;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Services;

public class ArbitragePair
{
    public string SymbolA { get; set; } = "";
    public string SymbolB { get; set; } = "";
    public decimal Ratio { get; set; }
    public decimal MeanRatio { get; set; }
    public decimal StdDev { get; set; }
    public decimal ZScore { get; set; }
}

public class ArbitrageTrade
{
    public string LongSymbol { get; set; } = "";
    public string ShortSymbol { get; set; } = "";
    public decimal EntryRatio { get; set; }
    public decimal EntryZScore { get; set; }
    public DateTime EntryTime { get; set; }
    public decimal LongEntryPrice { get; set; }
    public decimal ShortEntryPrice { get; set; }
    public decimal PositionSize { get; set; }
}

public class ArbitrageBot
{
    private readonly BinanceService _binance;
    private readonly NotificationService _notifications;
    private readonly ILogger<ArbitrageBot> _logger;
    private readonly IConfiguration _config;

    public ArbitrageBot(BinanceService binance, NotificationService notifications,
        IConfiguration config, ILogger<ArbitrageBot> logger)
    {
        _binance = binance;
        _notifications = notifications;
        _config = config;
        _logger = logger;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var requestedPaperMode = bool.Parse(_config["PaperTrading:Enabled"] ?? "true");
        if (!requestedPaperMode)
            _logger.LogWarning("PaperTrading:Enabled=false ignorado: Arbitrage Bot es PAPER ONLY.");
        var investment = decimal.Parse(_config["Arbitrage:Investment"] ?? "500");
        var entryZScore = decimal.Parse(_config["Arbitrage:EntryZScore"] ?? "2.0");
        var exitZScore = decimal.Parse(_config["Arbitrage:ExitZScore"] ?? "0.5");
        var stopZScore = decimal.Parse(_config["Arbitrage:StopZScore"] ?? "3.5");
        var lookbackPeriod = int.Parse(_config["Arbitrage:LookbackPeriod"] ?? "100");

        // Pares correlacionados para arbitraje
        var pairs = new List<(string A, string B)>
        {
            ("BTCUSDT", "ETHUSDT"),
            ("ETHUSDT", "BNBUSDT"),
            ("SOLUSDT", "ETHUSDT"),
            ("BNBUSDT", "SOLUSDT")
        };

        decimal paperBalance = investment;
        decimal initialBalance = investment;
        decimal totalProfit = 0;
        int totalTrades = 0;
        int wins = 0;
        decimal peakBalance = paperBalance;
        decimal maxDrawdown = 0;

        var activeTrades = new Dictionary<string, ArbitrageTrade>();
        var tradeHistory = new List<(string Pair, decimal Pnl, string Reason)>();

        Console.ForegroundColor = ConsoleColor.Magenta;
        Console.WriteLine($"\n  ╔══════════════════════════════════════════════╗");
        Console.WriteLine("  ║       ARBITRAGE BOT [PAPER ONLY]                ║");
        Console.WriteLine($"  ╚══════════════════════════════════════════════╝");
        Console.ResetColor();
        Console.WriteLine($"  Inversion:     ${investment:F2}");
        Console.WriteLine($"  Entry Z-Score: {entryZScore} | Exit: {exitZScore} | Stop: {stopZScore}");
        Console.WriteLine($"  Lookback:      {lookbackPeriod} periodos");
        Console.WriteLine($"  Pares:");
        foreach (var p in pairs)
            Console.WriteLine($"    - {p.A} / {p.B}");
        Console.WriteLine();

        _logger.LogInformation("=== Arbitrage Bot iniciado === ${Investment:F2} | Pares: {Count}",
            investment, pairs.Count);

        _notifications.SendAlert("Arbitrage Bot Iniciado",
            $"${investment:F2} | {pairs.Count} pares | Z-entry: {entryZScore}");

        // Historial de ratios para calcular media y desviacion
        var ratioHistory = new Dictionary<string, List<decimal>>();
        foreach (var p in pairs)
            ratioHistory[$"{p.A}/{p.B}"] = new List<decimal>();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Obtener precios actuales
                var prices = new Dictionary<string, decimal>();
                var symbols = pairs.SelectMany(p => new[] { p.A, p.B }).Distinct();
                foreach (var symbol in symbols)
                {
                    var price = await _binance.GetCurrentPriceAsync(symbol);
                    if (price > 0) prices[symbol] = price;
                }

                if (prices.Count < symbols.Count())
                {
                    _logger.LogWarning("[ARB] No se obtuvieron todos los precios");
                    await Task.Delay(10000, ct);
                    continue;
                }

                foreach (var (symbolA, symbolB) in pairs)
                {
                    var pairKey = $"{symbolA}/{symbolB}";
                    var priceA = prices[symbolA];
                    var priceB = prices[symbolB];
                    var ratio = priceA / priceB;

                    // Acumular historial
                    ratioHistory[pairKey].Add(ratio);

                    // Necesitamos suficiente historial
                    if (ratioHistory[pairKey].Count < lookbackPeriod)
                    {
                        if (ratioHistory[pairKey].Count % 20 == 0)
                            _logger.LogInformation("[ARB] {Pair} Acumulando datos: {Count}/{Need}",
                                pairKey, ratioHistory[pairKey].Count, lookbackPeriod);
                        continue;
                    }

                    // Mantener ventana deslizante
                    if (ratioHistory[pairKey].Count > lookbackPeriod * 2)
                        ratioHistory[pairKey].RemoveRange(0, ratioHistory[pairKey].Count - lookbackPeriod);

                    var recentRatios = ratioHistory[pairKey].TakeLast(lookbackPeriod).ToList();
                    var mean = recentRatios.Average();
                    var stdDev = CalculateStdDev(recentRatios, mean);

                    if (stdDev == 0) continue;

                    var zScore = (ratio - mean) / stdDev;

                    // Check posicion activa
                    if (activeTrades.TryGetValue(pairKey, out var trade))
                    {
                        // Calcular PnL
                        var longPnl = trade.LongSymbol == symbolA
                            ? (priceA - trade.LongEntryPrice) / trade.LongEntryPrice * 100
                            : (priceB - trade.LongEntryPrice) / trade.LongEntryPrice * 100;

                        var shortPnl = trade.ShortSymbol == symbolA
                            ? (trade.ShortEntryPrice - priceA) / trade.ShortEntryPrice * 100
                            : (trade.ShortEntryPrice - priceB) / trade.ShortEntryPrice * 100;

                        var combinedPnl = (longPnl + shortPnl) / 2;
                        var pnlUsd = trade.PositionSize * combinedPnl / 100;

                        _logger.LogInformation("[ARB] {Pair} Z:{Z:F2} | L:{Long}({LPnl:F2}%) S:{Short}({SPnl:F2}%) | PnL: {Pnl:F2}% (${Usd:F2})",
                            pairKey, zScore, trade.LongSymbol, longPnl, trade.ShortSymbol, shortPnl, combinedPnl, pnlUsd);

                        // Exit: z-score revertio a la media
                        if (Math.Abs(zScore) <= exitZScore)
                        {
                            var fee = trade.PositionSize * 2 * 0.001m; // 0.1% * 2 lados
                            var netPnl = pnlUsd - fee;
                            paperBalance += netPnl;
                            totalProfit += netPnl;
                            totalTrades++;
                            if (netPnl > 0) wins++;

                            if (paperBalance > peakBalance) peakBalance = paperBalance;
                            var dd = (peakBalance - paperBalance) / peakBalance * 100;
                            if (dd > maxDrawdown) maxDrawdown = dd;

                            tradeHistory.Add((pairKey, netPnl, "Mean Reversion"));
                            activeTrades.Remove(pairKey);

                            _logger.LogInformation("[ARB] CERRADO {Pair} | Mean Reversion | PnL: ${Pnl:F2} | Balance: ${Bal:F2}",
                                pairKey, netPnl, paperBalance);

                            Console.ForegroundColor = netPnl >= 0 ? ConsoleColor.Green : ConsoleColor.Red;
                            Console.WriteLine($"\n  [ARB CLOSE] {pairKey} | Mean Reversion | PnL: ${netPnl:F2} | Balance: ${paperBalance:F2}");
                            Console.ResetColor();

                            _notifications.SendTradeNotification(
                                $"Arb Close - {pairKey}",
                                $"PnL: ${netPnl:F2} | Balance: ${paperBalance:F2}",
                                netPnl > 0);
                        }
                        // Stop loss
                        else if (Math.Abs(zScore) >= stopZScore)
                        {
                            var fee = trade.PositionSize * 2 * 0.001m;
                            var netPnl = pnlUsd - fee;
                            paperBalance += netPnl;
                            totalProfit += netPnl;
                            totalTrades++;
                            if (netPnl > 0) wins++;

                            if (paperBalance > peakBalance) peakBalance = paperBalance;
                            var dd = (peakBalance - paperBalance) / peakBalance * 100;
                            if (dd > maxDrawdown) maxDrawdown = dd;

                            tradeHistory.Add((pairKey, netPnl, "Stop Loss"));
                            activeTrades.Remove(pairKey);

                            _logger.LogInformation("[ARB] STOP {Pair} | Z:{Z:F2} | PnL: ${Pnl:F2} | Balance: ${Bal:F2}",
                                pairKey, zScore, netPnl, paperBalance);

                            Console.ForegroundColor = ConsoleColor.Red;
                            Console.WriteLine($"\n  [ARB STOP] {pairKey} | Z: {zScore:F2} | PnL: ${netPnl:F2} | Balance: ${paperBalance:F2}");
                            Console.ResetColor();
                        }
                    }
                    else
                    {
                        // Entrada: z-score extremo
                        if (Math.Abs(zScore) >= entryZScore && activeTrades.Count < 2)
                        {
                            var positionSize = paperBalance * 0.25m; // 25% del balance por trade

                            string longSym, shortSym;
                            decimal longPrice, shortPrice;

                            if (zScore > 0)
                            {
                                // Ratio alto: A sobrevaluado vs B -> short A, long B
                                shortSym = symbolA; shortPrice = priceA;
                                longSym = symbolB; longPrice = priceB;
                            }
                            else
                            {
                                // Ratio bajo: A subvaluado vs B -> long A, short B
                                longSym = symbolA; longPrice = priceA;
                                shortSym = symbolB; shortPrice = priceB;
                            }

                            activeTrades[pairKey] = new ArbitrageTrade
                            {
                                LongSymbol = longSym,
                                ShortSymbol = shortSym,
                                EntryRatio = ratio,
                                EntryZScore = zScore,
                                EntryTime = DateTime.UtcNow,
                                LongEntryPrice = longPrice,
                                ShortEntryPrice = shortPrice,
                                PositionSize = positionSize
                            };

                            _logger.LogInformation(
                                "[ARB] ENTRADA {Pair} | Z:{Z:F2} | Long {Long} @ ${LP:F2} | Short {Short} @ ${SP:F2} | Size: ${Size:F2}",
                                pairKey, zScore, longSym, longPrice, shortSym, shortPrice, positionSize);

                            Console.ForegroundColor = ConsoleColor.Cyan;
                            Console.WriteLine($"\n  [ARB OPEN] {pairKey} Z:{zScore:F2} | Long {longSym} @ ${longPrice:F2} | Short {shortSym} @ ${shortPrice:F2}");
                            Console.ResetColor();

                            _notifications.SendSignalNotification("Arbitrage",
                                $"L:{longSym} S:{shortSym}", $"Z-Score: {zScore:F2} | Ratio: {ratio:F6}", 0);
                        }
                    }
                }

                // Resumen
                var returnPct = (paperBalance - initialBalance) / initialBalance * 100;
                var winRate = totalTrades > 0 ? (decimal)wins / totalTrades * 100 : 0;

                Console.Write($"\r  ARB | Bal: ${paperBalance:F2} ({returnPct:+0.00;-0.00}%) | Active: {activeTrades.Count} | W/T: {wins}/{totalTrades} ({winRate:F0}%) | DD: {maxDrawdown:F2}%  ");

                _logger.LogInformation(
                    "[ARB] Balance: ${Bal:F2} ({Ret:F2}%) | Active: {Act} | W/T: {W}/{T} | DD: {DD:F2}%",
                    paperBalance, returnPct, activeTrades.Count, wins, totalTrades, maxDrawdown);

                await Task.Delay(15000, ct); // Check cada 15 seg
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[ARB] Error");
                await Task.Delay(10000, ct);
            }
        }

        // Reporte final
        var finalReturn = (paperBalance - initialBalance) / initialBalance * 100;
        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Magenta;
        Console.WriteLine($"\n  === ARBITRAGE BOT REPORTE FINAL ===");
        Console.ResetColor();
        Console.WriteLine($"  Balance: ${initialBalance:F2} -> ${paperBalance:F2} ({finalReturn:+0.00;-0.00}%)");
        Console.WriteLine($"  Profit: ${totalProfit:F2} | Trades: {totalTrades} | Wins: {wins}");
        Console.WriteLine($"  Max drawdown: {maxDrawdown:F2}%");

        if (tradeHistory.Count > 0)
        {
            Console.WriteLine($"\n  Historial:");
            foreach (var t in tradeHistory)
            {
                Console.ForegroundColor = t.Pnl >= 0 ? ConsoleColor.Green : ConsoleColor.Red;
                Console.WriteLine($"    {t.Pair,-20} ${t.Pnl:F2} | {t.Reason}");
            }
            Console.ResetColor();
        }

        _notifications.SendAlert("Arbitrage Bot Detenido",
            $"Balance: ${paperBalance:F2} ({finalReturn:+0.00;-0.00}%) | Trades: {totalTrades}");
    }

    private static decimal CalculateStdDev(List<decimal> values, decimal mean)
    {
        var sumSquares = values.Sum(v => (v - mean) * (v - mean));
        return (decimal)Math.Sqrt((double)(sumSquares / values.Count));
    }
}
