using Binance.Net.Enums;
using Futuros.Bot.Exchange;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Services;

public class GridOrder
{
    public decimal Price { get; set; }
    public decimal Quantity { get; set; }
    public bool IsBuy { get; set; }
    public bool Filled { get; set; }
    public DateTime? FilledAt { get; set; }
    public decimal? PnlOnClose { get; set; }
}

public class GridTradingBot
{
    private readonly BinanceService _binance;
    private readonly NotificationService _notifications;
    private readonly ILogger<GridTradingBot> _logger;
    private readonly IConfiguration _config;

    public GridTradingBot(BinanceService binance, NotificationService notifications,
        IConfiguration config, ILogger<GridTradingBot> logger)
    {
        _binance = binance;
        _notifications = notifications;
        _config = config;
        _logger = logger;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var symbol = _config["GridTrading:Symbol"] ?? "BTCUSDT";
        var gridCount = int.Parse(_config["GridTrading:GridCount"] ?? "10");
        var totalInvestment = decimal.Parse(_config["GridTrading:Investment"] ?? "800");
        var upperPrice = decimal.Parse(_config["GridTrading:UpperPrice"] ?? "0");
        var lowerPrice = decimal.Parse(_config["GridTrading:LowerPrice"] ?? "0");
        var paperMode = bool.Parse(_config["PaperTrading:Enabled"] ?? "true");

        var currentPrice = await _binance.GetCurrentPriceAsync(symbol);
        if (currentPrice == 0)
        {
            _logger.LogError("No se pudo obtener precio de {Symbol}", symbol);
            return;
        }

        // Auto-calcular rango si no se especifica (+-3% del precio actual)
        if (upperPrice == 0) upperPrice = currentPrice * 1.03m;
        if (lowerPrice == 0) lowerPrice = currentPrice * 0.97m;

        var gridSpacing = (upperPrice - lowerPrice) / gridCount;
        var investmentPerGrid = totalInvestment / gridCount;

        // Crear grilla de ordenes
        var gridOrders = new List<GridOrder>();
        for (int i = 0; i <= gridCount; i++)
        {
            var price = lowerPrice + (gridSpacing * i);
            var qty = investmentPerGrid / price;
            gridOrders.Add(new GridOrder
            {
                Price = Math.Round(price, 2),
                Quantity = Math.Round(qty, 6),
                IsBuy = price < currentPrice,
                Filled = false
            });
        }

        // Stats
        decimal paperBalance = totalInvestment;
        decimal initialBalance = totalInvestment;
        decimal totalProfit = 0;
        int completedCycles = 0;
        decimal peakBalance = paperBalance;
        decimal maxDrawdown = 0;

        // Holdings tracking
        var holdings = new Dictionary<decimal, GridOrder>(); // precio -> orden de compra llenada

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"\n  ╔══════════════════════════════════════════════╗");
        Console.WriteLine($"  ║         GRID TRADING BOT {(paperMode ? "[PAPER]" : "[LIVE]"),-10}        ║");
        Console.WriteLine($"  ╚══════════════════════════════════════════════╝");
        Console.ResetColor();
        Console.WriteLine($"  Symbol:     {symbol}");
        Console.WriteLine($"  Precio:     ${currentPrice:F2}");
        Console.WriteLine($"  Rango:      ${lowerPrice:F2} - ${upperPrice:F2}");
        Console.WriteLine($"  Grids:      {gridCount} | Spacing: ${gridSpacing:F2}");
        Console.WriteLine($"  Inversion:  ${totalInvestment:F2} (${investmentPerGrid:F2}/grid)");
        Console.WriteLine($"  Modo:       {(paperMode ? "PAPER - sin ordenes reales" : "LIVE")}");
        Console.WriteLine();

        _logger.LogInformation("=== Grid Bot iniciado === {Symbol} | ${Lower:F2}-${Upper:F2} | {Grids} grids | ${Investment:F2}",
            symbol, lowerPrice, upperPrice, gridCount, totalInvestment);

        _notifications.SendAlert("Grid Bot Iniciado",
            $"{symbol} | ${lowerPrice:F2}-${upperPrice:F2} | {gridCount} grids | ${totalInvestment:F2}");

        // Mostrar grilla inicial
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine("  Grilla de ordenes:");
        foreach (var order in gridOrders)
        {
            var marker = order.IsBuy ? "BUY " : "SELL";
            var priceMarker = Math.Abs(order.Price - currentPrice) < gridSpacing / 2 ? " <-- precio actual" : "";
            Console.WriteLine($"    [{marker}] ${order.Price:F2} qty: {order.Quantity:F6}{priceMarker}");
        }
        Console.ResetColor();
        Console.WriteLine();

        decimal lastPrice = currentPrice;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                currentPrice = await _binance.GetCurrentPriceAsync(symbol);
                if (currentPrice == 0)
                {
                    await Task.Delay(5000, ct);
                    continue;
                }

                // Verificar si el precio cruzo alguna linea de grid
                foreach (var order in gridOrders)
                {
                    if (order.Filled) continue;

                    // BUY: precio baja y cruza el nivel
                    if (order.IsBuy && lastPrice > order.Price && currentPrice <= order.Price)
                    {
                        if (!paperMode)
                            await _binance.PlaceMarketOrderAsync(symbol, OrderSide.Buy);

                        order.Filled = true;
                        order.FilledAt = DateTime.UtcNow;

                        var fee = order.Quantity * order.Price * 0.001m; // 0.1% spot fee
                        paperBalance -= fee;

                        holdings[order.Price] = order;

                        _logger.LogInformation("[GRID] BUY {Symbol} @ ${Price:F2} | Qty: {Qty:F6} | Fee: ${Fee:F4}",
                            symbol, order.Price, order.Quantity, fee);

                        Console.ForegroundColor = ConsoleColor.Green;
                        Console.WriteLine($"  [GRID BUY] ${order.Price:F2} | Qty: {order.Quantity:F6} | Balance: ${paperBalance:F2}");
                        Console.ResetColor();

                        _notifications.SendSignalNotification("Grid Bot",
                            $"BUY {symbol}", $"Grid @ ${order.Price:F2}", order.Price);
                    }

                    // SELL: precio sube y cruza el nivel (solo si tenemos holding de un nivel inferior)
                    if (!order.IsBuy && lastPrice < order.Price && currentPrice >= order.Price)
                    {
                        // Buscar el holding mas cercano por debajo
                        var matchingBuy = holdings
                            .Where(h => h.Key < order.Price)
                            .OrderByDescending(h => h.Key)
                            .FirstOrDefault();

                        if (matchingBuy.Value != null)
                        {
                            if (!paperMode)
                                await _binance.PlaceMarketOrderAsync(symbol, OrderSide.Sell);

                            var buyPrice = matchingBuy.Key;
                            var profit = (order.Price - buyPrice) * matchingBuy.Value.Quantity;
                            var fee = order.Quantity * order.Price * 0.001m;
                            profit -= fee;

                            totalProfit += profit;
                            paperBalance += profit;
                            completedCycles++;

                            holdings.Remove(buyPrice);

                            // Reset buy order para que pueda volver a llenarse
                            matchingBuy.Value.Filled = false;
                            matchingBuy.Value.FilledAt = null;
                            order.Filled = false;

                            if (paperBalance > peakBalance) peakBalance = paperBalance;
                            var dd = (peakBalance - paperBalance) / peakBalance * 100;
                            if (dd > maxDrawdown) maxDrawdown = dd;

                            _logger.LogInformation(
                                "[GRID] SELL {Symbol} @ ${Price:F2} | Profit: ${Profit:F4} | Total: ${Total:F2} | Cycles: {Cycles}",
                                symbol, order.Price, profit, totalProfit, completedCycles);

                            Console.ForegroundColor = ConsoleColor.Yellow;
                            Console.WriteLine($"  [GRID SELL] ${order.Price:F2} | Profit: ${profit:F4} | Total: ${totalProfit:F2} | Cycles: {completedCycles}");
                            Console.ResetColor();

                            _notifications.SendTradeNotification(
                                $"Grid Cycle #{completedCycles}",
                                $"Buy: ${buyPrice:F2} -> Sell: ${order.Price:F2}\nProfit: ${profit:F4} | Total: ${totalProfit:F2}",
                                profit > 0);
                        }
                    }
                }

                lastPrice = currentPrice;

                // Resumen periodico cada 30 segundos
                var returnPct = (paperBalance - initialBalance) / initialBalance * 100;
                var unrealizedValue = holdings.Sum(h => h.Value.Quantity * (currentPrice - h.Key));

                _logger.LogInformation(
                    "[GRID] ${Price:F2} | Balance: ${Bal:F2} ({Ret:F2}%) | Profit: ${Prof:F2} | Holdings: {H} | Cycles: {C} | DD: {DD:F2}%",
                    currentPrice, paperBalance, returnPct, totalProfit, holdings.Count, completedCycles, maxDrawdown);

                Console.ForegroundColor = returnPct >= 0 ? ConsoleColor.Green : ConsoleColor.Red;
                Console.Write($"\r  GRID | ${currentPrice:F2} | Bal: ${paperBalance:F2} ({returnPct:+0.00;-0.00}%) | Prof: ${totalProfit:F2} | Hold: {holdings.Count} | Cycles: {completedCycles}  ");
                Console.ResetColor();

                await Task.Delay(10000, ct); // Check cada 10 seg
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[GRID] Error");
                await Task.Delay(10000, ct);
            }
        }

        // Reporte final
        var finalReturn = (paperBalance - initialBalance) / initialBalance * 100;
        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"\n  === GRID BOT REPORTE FINAL ===");
        Console.ResetColor();
        Console.WriteLine($"  Balance: ${initialBalance:F2} -> ${paperBalance:F2} ({finalReturn:+0.00;-0.00}%)");
        Console.WriteLine($"  Profit realizado: ${totalProfit:F2}");
        Console.WriteLine($"  Ciclos completados: {completedCycles}");
        Console.WriteLine($"  Holdings abiertos: {holdings.Count}");
        Console.WriteLine($"  Max drawdown: {maxDrawdown:F2}%");

        _notifications.SendAlert("Grid Bot Detenido",
            $"Balance: ${paperBalance:F2} ({finalReturn:+0.00;-0.00}%) | Profit: ${totalProfit:F2} | Cycles: {completedCycles}");
    }
}
