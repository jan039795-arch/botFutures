using Binance.Net.Enums;
using Futuros.Bot.Exchange;
using Futuros.Bot.Models;
using Futuros.Bot.Services;
using Futuros.Bot.Strategies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace Futuros.Bot;

class Program
{
    static async Task Main(string[] args)
    {
        var config = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .Build();

        // Configurar Serilog para archivo + consola
        var logDir = Path.Combine(AppContext.BaseDirectory, "logs");
        Directory.CreateDirectory(logDir);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                Path.Combine(logDir, "futuros-.log"),
                rollingInterval: RollingInterval.Day,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss} [{Level:u3}] {Message:lj}{NewLine}{Exception}",
                retainedFileCountLimit: 30)
            .CreateLogger();

        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(config)
            .AddLogging(builder =>
            {
                builder.AddConsole();
                builder.AddSerilog(Log.Logger);
                builder.SetMinimumLevel(LogLevel.Information);
            })
            .AddSingleton<BinanceService>()
            .AddSingleton<BacktestService>()
            .AddSingleton<NotificationService>(sp => new NotificationService(sp.GetRequiredService<ILogger<NotificationService>>()))
            .AddSingleton<TradingBot>()
            .AddSingleton<GridTradingBot>()
            .AddSingleton<ArbitrageBot>()
            .AddSingleton<AutoCompoundService>()
            .BuildServiceProvider();

        // Estrategias disponibles
        var strategies = new List<IStrategy>
        {
            new EmaCrossoverStrategy(13, 34),       // EMA(13) x EMA(34) + EMA200 + ADX
            new RsiStrategy(14, 25, 75),            // RSI(14) niveles extremos + EMA200
            new BollingerBandsStrategy(20, 2.5),    // BB(20, 2.5σ) + EMA200 + RSI
            new MacdStrategy(12, 26, 9),            // MACD(12,26,9) + EMA200 + histograma
            new SupertrendStrategy(14, 3.5),        // Supertrend(14, 3.5) + EMA200 + ADX
            new TripleEmaRsiStrategy()              // EMA(21,55,200) + RSI + ATR + Vol
        };

        // Modo CLI: dotnet run -- backtest-all
        if (args.Length > 0)
        {
            switch (args[0].ToLower())
            {
                case "backtest-all":
                    await RunAllBacktests(services, strategies, config);
                    return;
                case "backtest-multi":
                    await RunMultiTimeframeBacktest(services, strategies, config);
                    return;
                case "backtest":
                    var idx = args.Length > 1 ? int.Parse(args[1]) - 1 : 0;
                    if (idx >= 0 && idx < strategies.Count)
                        await RunSingleBacktestDirect(services, strategies[idx], config);
                    return;
                case "price":
                    await ShowCurrentPrice(services);
                    return;
                case "live":
                    var stratIdx = args.Length > 1 ? int.Parse(args[1]) - 1 : 5; // Default: Triple EMA + RSI (#6)
                    if (stratIdx >= 0 && stratIdx < strategies.Count)
                        await RunLiveDirect(services, strategies[stratIdx]);
                    return;
                case "grid":
                    await RunGridDirect(services);
                    return;
                case "arb":
                    await RunArbDirect(services);
                    return;
                case "compound":
                    await RunCompoundDirect(services);
                    return;
                case "all-bots":
                    await RunAllBots(services, strategies);
                    return;
                case "test":
                    await TestRun.RunTest(services);
                    return;
                case "diag":
                    await DiagCheck.Run();
                    return;
            }
        }

        while (true)
        {
            SafeClear();
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("╔══════════════════════════════════════════════════════╗");
            Console.WriteLine("║         FUTUROS BOT - Binance Futures                ║");
            var paperEnabled = bool.Parse(config["PaperTrading:Enabled"] ?? "false");
            var paperBal = config["PaperTrading:InitialBalance"] ?? "3000";
            var modeLabel = paperEnabled ? $"PAPER TRADING | ${paperBal} USD" : "LIVE TRADING";
            Console.WriteLine($"║   {modeLabel,-52}║");
            Console.WriteLine("╚══════════════════════════════════════════════════════╝");
            Console.ResetColor();
            Console.WriteLine();
            Console.WriteLine("  1. Backtest TODAS las estrategias (comparar)");
            Console.WriteLine("  2. Backtest una estrategia especifica");
            Console.WriteLine("  3. Trading en vivo (futuros)");
            Console.WriteLine("  4. Grid Trading Bot (spot)");
            Console.WriteLine("  5. Arbitrage Bot (pares correlacionados)");
            Console.WriteLine("  6. Auto-Compound (ganancias -> Earn)");
            Console.WriteLine("  7. TODOS los bots en paralelo");
            Console.WriteLine("  8. Ver precio actual");
            Console.WriteLine("  9. Configuracion actual");
            Console.WriteLine("  0. Salir");
            Console.WriteLine();
            Console.Write("  Selecciona una opcion: ");

            var option = Console.ReadLine();

            switch (option)
            {
                case "1":
                    await RunAllBacktests(services, strategies, config);
                    break;
                case "2":
                    await RunSingleBacktest(services, strategies, config);
                    break;
                case "3":
                    await RunLiveTrading(services, strategies);
                    break;
                case "4":
                    await RunGridTrading(services);
                    break;
                case "5":
                    await RunArbitrage(services);
                    break;
                case "6":
                    await RunAutoCompound(services);
                    break;
                case "7":
                    await RunAllBotsMenu(services, strategies);
                    break;
                case "8":
                    await ShowCurrentPrice(services);
                    break;
                case "9":
                    ShowConfig(config);
                    break;
                case "0":
                    return;
            }
        }
    }

    static async Task RunAllBacktests(ServiceProvider services, List<IStrategy> strategies, IConfiguration config)
    {
        SafeClear();
        Console.WriteLine("=== BACKTEST COMPARATIVO DE TODAS LAS ESTRATEGIAS ===\n");

        var binance = services.GetRequiredService<BinanceService>();
        var backtester = services.GetRequiredService<BacktestService>();
        var symbol = config["Binance:Symbol"] ?? "BTCUSDT";
        var intervalStr = config["Binance:Interval"] ?? "15m";
        var days = int.Parse(config["Backtest:DaysOfHistory"] ?? "30");
        var initialBalance = decimal.Parse(config["Backtest:InitialBalance"] ?? "1000");
        var interval = binance.ParseInterval(intervalStr);

        Console.WriteLine($"Descargando datos historicos: {symbol} | {intervalStr} | {days} dias...\n");

        var candles = await binance.GetHistoricalKlinesAsync(
            symbol, interval, DateTime.UtcNow.AddDays(-days));

        if (candles.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("No se pudieron obtener datos historicos.");
            Console.WriteLine("Verifica tu API key o conexion a internet.");
            Console.ResetColor();
            WaitForKey();
            return;
        }

        Console.WriteLine($"Velas obtenidas: {candles.Count}\n");

        var results = new List<BacktestResult>();

        foreach (var strategy in strategies)
        {
            Console.Write($"  Ejecutando {strategy.Name,-25}");
            var result = backtester.RunBacktest(strategy, candles, initialBalance);
            results.Add(result);
            Console.ForegroundColor = result.TotalPnlPercent >= 0 ? ConsoleColor.Green : ConsoleColor.Red;
            Console.WriteLine($" PnL: {result.TotalPnlPercent,8:F2}%");
            Console.ResetColor();
        }

        // Tabla comparativa
        Console.WriteLine();
        PrintComparisonTable(results);

        // Ranking
        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("=== RANKING POR RENDIMIENTO ===");
        Console.ResetColor();

        var ranked = results.OrderByDescending(r => r.TotalPnlPercent).ToList();
        for (int i = 0; i < ranked.Count; i++)
        {
            var medal = i switch { 0 => "1ro", 1 => "2do", 2 => "3ro", _ => $"{i + 1}to" };
            Console.ForegroundColor = i == 0 ? ConsoleColor.Green : ConsoleColor.White;
            Console.WriteLine($"  {medal}. {ranked[i].StrategyName,-25} PnL: {ranked[i].TotalPnlPercent,8:F2}% | " +
                $"WR: {ranked[i].WinRate:F1}% | PF: {ranked[i].ProfitFactor:F2} | " +
                $"DD: {ranked[i].MaxDrawdown:F2}% | Trades: {ranked[i].TotalTrades}");
        }
        Console.ResetColor();

        // Guardar log detallado de trades por estrategia
        var logDir = Path.Combine(AppContext.BaseDirectory, "logs");
        Directory.CreateDirectory(logDir);
        var logFile = Path.Combine(logDir, $"backtest-{DateTime.Now:yyyyMMdd-HHmmss}.log");

        using var writer = new StreamWriter(logFile);
        await writer.WriteLineAsync($"BACKTEST COMPARATIVO - {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        await writer.WriteLineAsync($"Symbol: {symbol} | Intervalo: {intervalStr} | Dias: {days} | Velas: {candles.Count}");
        await writer.WriteLineAsync($"Leverage: {config["Binance:Leverage"]}x | SL: {config["RiskManagement:StopLossPercent"]}% | TP: {config["RiskManagement:TakeProfitPercent"]}%");
        await writer.WriteLineAsync(new string('=', 120));

        var pad = "   ";
        foreach (var r in results)
        {
            await writer.WriteLineAsync($"\n{pad}ESTRATEGIA: {r.StrategyName}");
            await writer.WriteLineAsync($"{pad}Balance: ${r.InitialBalance:F2} -> ${r.FinalBalance:F2} | PnL: {r.TotalPnlPercent:F2}%");
            await writer.WriteLineAsync($"{pad}Trades: {r.TotalTrades} | Ganados: {r.WinningTrades} | Perdidos: {r.LosingTrades} | WR: {r.WinRate:F1}%");
            await writer.WriteLineAsync($"{pad}PF: {r.ProfitFactor:F2} | Sharpe: {r.SharpeRatio:F2} | MaxDD: {r.MaxDrawdown:F2}%");
            await writer.WriteLineAsync($"{pad}{new string('-', 110)}");
            await writer.WriteLineAsync(string.Format("{0}{1,-20} {2,-6} {3,12} {4,12} {5,9} {6,12} {7,-25}",
                pad, "Fecha", "Dir", "Entrada", "Salida", "PnL%", "PnL$", "Razon"));
            await writer.WriteLineAsync($"{pad}{new string('-', 110)}");

            foreach (var t in r.Trades)
            {
                var icon = t.PnlAbsolute >= 0 ? "WIN " : "LOSS";
                await writer.WriteLineAsync(string.Format("{0}[{1}] {2,-20} {3,-6} {4,12:F2} {5,12:F2} {6,8:F2}% {7,11:F2}$ {8,-25}",
                    pad, icon, t.EntryTime.ToString("MM/dd HH:mm"), t.Direction, t.EntryPrice, t.ExitPrice,
                    t.PnlPercent, t.PnlAbsolute, t.ExitReason));
            }

            await writer.WriteLineAsync(new string('=', 120));
        }

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"\n  Log detallado guardado en: {logFile}");
        Console.ResetColor();

        WaitForKey();
    }

    static async Task RunSingleBacktest(ServiceProvider services, List<IStrategy> strategies, IConfiguration config)
    {
        SafeClear();
        Console.WriteLine("=== SELECCIONAR ESTRATEGIA PARA BACKTEST ===\n");

        for (int i = 0; i < strategies.Count; i++)
            Console.WriteLine($"  {i + 1}. {strategies[i].Name} - {strategies[i].Description}");

        Console.Write("\n  Selecciona: ");
        if (!int.TryParse(Console.ReadLine(), out int idx) || idx < 1 || idx > strategies.Count)
            return;

        var strategy = strategies[idx - 1];
        var binance = services.GetRequiredService<BinanceService>();
        var backtester = services.GetRequiredService<BacktestService>();
        var symbol = config["Binance:Symbol"] ?? "BTCUSDT";
        var intervalStr = config["Binance:Interval"] ?? "15m";
        var days = int.Parse(config["Backtest:DaysOfHistory"] ?? "30");
        var initialBalance = decimal.Parse(config["Backtest:InitialBalance"] ?? "1000");
        var interval = binance.ParseInterval(intervalStr);

        Console.WriteLine($"\nDescargando datos: {symbol} | {intervalStr} | {days} dias...");

        var candles = await binance.GetHistoricalKlinesAsync(
            symbol, interval, DateTime.UtcNow.AddDays(-days));

        if (candles.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("No se pudieron obtener datos.");
            Console.ResetColor();
            WaitForKey();
            return;
        }

        var result = backtester.RunBacktest(strategy, candles, initialBalance);

        SafeClear();
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"=== RESULTADO: {strategy.Name} ===\n");
        Console.ResetColor();

        Console.WriteLine($"  Balance inicial:  ${result.InitialBalance:F2}");
        Console.ForegroundColor = result.TotalPnlPercent >= 0 ? ConsoleColor.Green : ConsoleColor.Red;
        Console.WriteLine($"  Balance final:    ${result.FinalBalance:F2}");
        Console.WriteLine($"  PnL:              {result.TotalPnlPercent:F2}%");
        Console.ResetColor();
        Console.WriteLine($"  Total trades:     {result.TotalTrades}");
        Console.WriteLine($"  Ganados:          {result.WinningTrades}");
        Console.WriteLine($"  Perdidos:         {result.LosingTrades}");
        Console.WriteLine($"  Win rate:         {result.WinRate:F1}%");
        Console.WriteLine($"  Profit factor:    {result.ProfitFactor:F2}");
        Console.WriteLine($"  Max drawdown:     {result.MaxDrawdown:F2}%");
        Console.WriteLine($"  Sharpe ratio:     {result.SharpeRatio:F2}");
        Console.WriteLine($"  Avg win:          {result.AverageWin:F2}%");
        Console.WriteLine($"  Avg loss:         {result.AverageLoss:F2}%");

        if (result.Trades.Count > 0)
        {
            Console.WriteLine($"\n  --- Ultimos 10 trades ---");
            Console.WriteLine("  {0,-20} {1,-6} {2,10} {3,10} {4,8} {5,-15}",
                "Entrada", "Dir", "Entry", "Exit", "PnL%", "Razon");
            foreach (var t in result.Trades.TakeLast(10))
            {
                Console.ForegroundColor = t.PnlAbsolute >= 0 ? ConsoleColor.Green : ConsoleColor.Red;
                Console.WriteLine($"  {t.EntryTime:MM/dd HH:mm,-20} {t.Direction,-6} {t.EntryPrice,10:F2} {t.ExitPrice,10:F2} {t.PnlPercent,8:F2} {t.ExitReason,-15}");
            }
            Console.ResetColor();
        }

        WaitForKey();
    }

    static async Task RunLiveTrading(ServiceProvider services, List<IStrategy> strategies)
    {
        SafeClear();
        Console.WriteLine("=== TRADING EN VIVO (PAPER TRADING) ===\n");

        for (int i = 0; i < strategies.Count; i++)
            Console.WriteLine($"  {i + 1}. {strategies[i].Name} - {strategies[i].Description}");

        Console.Write("\n  Selecciona estrategia: ");
        if (!int.TryParse(Console.ReadLine(), out int idx) || idx < 1 || idx > strategies.Count)
            return;

        var strategy = strategies[idx - 1];
        var bot = services.GetRequiredService<TradingBot>();

        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"\n  Iniciando bot con: {strategy.Name}");
        Console.WriteLine("  Presiona Ctrl+C para detener\n");
        Console.ResetColor();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        await bot.RunLiveAsync(strategy, cts.Token);

        WaitForKey();
    }

    static async Task ShowCurrentPrice(ServiceProvider services)
    {
        var binance = services.GetRequiredService<BinanceService>();
        var symbols = binance.GetSymbols();
        Console.WriteLine("\n  Precios actuales:");
        foreach (var symbol in symbols)
        {
            var price = await binance.GetCurrentPriceAsync(symbol);
            Console.WriteLine($"    {symbol,-10} ${price:F2}");
        }
        Console.WriteLine();
        WaitForKey();
    }

    static void ShowConfig(IConfiguration config)
    {
        SafeClear();
        Console.WriteLine("=== CONFIGURACION ACTUAL ===\n");
        Console.WriteLine($"  Symbol:         {config["Binance:Symbol"]}");
        Console.WriteLine($"  Testnet:        {config["Binance:UseTestnet"]}");
        Console.WriteLine($"  Leverage:       {config["Binance:Leverage"]}x");
        Console.WriteLine($"  Cantidad:       {config["Binance:OrderQuantity"]}");
        Console.WriteLine($"  Intervalo:      {config["Binance:Interval"]}");
        Console.WriteLine($"  Stop Loss:      {config["RiskManagement:StopLossPercent"]}%");
        Console.WriteLine($"  Take Profit:    {config["RiskManagement:TakeProfitPercent"]}%");
        Console.WriteLine($"  Dias backtest:  {config["Backtest:DaysOfHistory"]}");
        Console.WriteLine($"  Balance init:   ${config["Backtest:InitialBalance"]}");
        Console.WriteLine($"\n  Edita appsettings.json para cambiar la configuracion.");
        WaitForKey();
    }

    static void PrintComparisonTable(List<BacktestResult> results)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("=== TABLA COMPARATIVA ===");
        Console.ResetColor();
        Console.WriteLine("  {0,-25} {1,8} {2,6} {3,6} {4,7} {5,7} {6,7} {7,7} {8,7}",
            "Estrategia", "PnL%", "WR%", "PF", "DD%", "Trades", "Sharpe", "AvgW%", "AvgL%");
        Console.WriteLine("  " + new string('-', 90));

        foreach (var r in results)
        {
            Console.ForegroundColor = r.TotalPnlPercent >= 0 ? ConsoleColor.Green : ConsoleColor.Red;
            Console.WriteLine($"  {r.StrategyName,-25} {r.TotalPnlPercent,8:F2} {r.WinRate,6:F1} {r.ProfitFactor,6:F2} {r.MaxDrawdown,7:F2} {r.TotalTrades,7} {r.SharpeRatio,7:F2} {r.AverageWin,7:F2} {r.AverageLoss,7:F2}");
        }
        Console.ResetColor();
    }

    static void WaitForKey()
    {
        if (Console.IsInputRedirected) return;
        Console.WriteLine("\n  Presiona cualquier tecla para continuar...");
        Console.ReadKey(true);
    }

    static void SafeClear()
    {
        try { Console.Clear(); } catch { Console.WriteLine(); }
    }

    static async Task RunSingleBacktestDirect(ServiceProvider services, IStrategy strategy, IConfiguration config)
    {
        var binance = services.GetRequiredService<BinanceService>();
        var backtester = services.GetRequiredService<BacktestService>();
        var symbol = config["Binance:Symbol"] ?? "BTCUSDT";
        var intervalStr = config["Binance:Interval"] ?? "15m";
        var days = int.Parse(config["Backtest:DaysOfHistory"] ?? "30");
        var initialBalance = decimal.Parse(config["Backtest:InitialBalance"] ?? "1000");
        var interval = binance.ParseInterval(intervalStr);

        Console.WriteLine($"\nBacktest: {strategy.Name} | {symbol} | {intervalStr} | {days} dias...");
        var candles = await binance.GetHistoricalKlinesAsync(symbol, interval, DateTime.UtcNow.AddDays(-days));
        if (candles.Count == 0) { Console.WriteLine("No se pudieron obtener datos."); return; }

        var result = backtester.RunBacktest(strategy, candles, initialBalance);
        Console.WriteLine($"Balance: ${result.InitialBalance:F2} -> ${result.FinalBalance:F2} ({result.TotalPnlPercent:F2}%)");
        Console.WriteLine($"Trades: {result.TotalTrades} | WR: {result.WinRate:F1}% | PF: {result.ProfitFactor:F2} | DD: {result.MaxDrawdown:F2}%");
    }

    static async Task RunMultiTimeframeBacktest(ServiceProvider services, List<IStrategy> strategies, IConfiguration config)
    {
        Console.WriteLine("\n=== BACKTEST MULTI-TIMEFRAME ===\n");

        var binance = services.GetRequiredService<BinanceService>();
        var backtester = services.GetRequiredService<BacktestService>();
        var symbol = config["Binance:Symbol"] ?? "BTCUSDT";
        var days = int.Parse(config["Backtest:DaysOfHistory"] ?? "30");
        var initialBalance = decimal.Parse(config["Backtest:InitialBalance"] ?? "1000");

        var timeframes = new[] { "5m", "15m", "30m", "1h", "4h" };

        // Header
        Console.WriteLine("  {0,-25} {1,8} {2,8} {3,8} {4,8} {5,8}",
            "Estrategia", "5m", "15m", "30m", "1h", "4h");
        Console.WriteLine("  " + new string('-', 70));

        foreach (var strategy in strategies)
        {
            Console.Write($"  {strategy.Name,-25}");

            foreach (var tf in timeframes)
            {
                var interval = binance.ParseInterval(tf);
                var candles = await binance.GetHistoricalKlinesAsync(symbol, interval, DateTime.UtcNow.AddDays(-days));

                if (candles.Count < 100)
                {
                    Console.Write(" {0,8}", "N/A");
                    continue;
                }

                var result = backtester.RunBacktest(strategy, candles, initialBalance);
                Console.ForegroundColor = result.TotalPnlPercent >= 0 ? ConsoleColor.Green : ConsoleColor.Red;
                Console.Write($" {result.TotalPnlPercent,7:F1}%");
                Console.ResetColor();
            }
            Console.WriteLine();
        }

        // Mejor combinacion
        Console.WriteLine("\n  Buscando mejor combinacion estrategia + timeframe...\n");

        BacktestResult? best = null;
        string bestTf = "";

        foreach (var strategy in strategies)
        {
            foreach (var tf in timeframes)
            {
                var interval = binance.ParseInterval(tf);
                var candles = await binance.GetHistoricalKlinesAsync(symbol, interval, DateTime.UtcNow.AddDays(-days));
                if (candles.Count < 100) continue;

                var result = backtester.RunBacktest(strategy, candles, initialBalance);
                if (best == null || result.TotalPnlPercent > best.TotalPnlPercent)
                {
                    best = result;
                    bestTf = tf;
                }
            }
        }

        if (best != null)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"  MEJOR: {best.StrategyName} en {bestTf}");
            Console.ForegroundColor = best.TotalPnlPercent >= 0 ? ConsoleColor.Green : ConsoleColor.Red;
            Console.WriteLine($"  PnL: {best.TotalPnlPercent:F2}% | WR: {best.WinRate:F1}% | PF: {best.ProfitFactor:F2} | DD: {best.MaxDrawdown:F2}% | Trades: {best.TotalTrades}");
            Console.ResetColor();
        }
    }

    static async Task RunLiveDirect(ServiceProvider services, IStrategy strategy)
    {
        var bot = services.GetRequiredService<TradingBot>();

        Console.WriteLine($"\n=== TRADING EN VIVO (PAPER) ===");
        Console.WriteLine($"Estrategia: {strategy.Name}");
        Console.WriteLine($"Presiona Ctrl+C para detener\n");

        using var cts = new CancellationTokenSource();

        // Ctrl+C
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Console.WriteLine("\n  Deteniendo bot (guardando estado)...");
            cts.Cancel();
        };

        // SIGTERM (AWS, Docker, systemd)
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            if (!cts.IsCancellationRequested)
            {
                Console.WriteLine("\n  SIGTERM recibido, deteniendo...");
                cts.Cancel();
            }
        };

        await bot.RunLiveAsync(strategy, cts.Token);
    }

    static async Task RunGridTrading(ServiceProvider services)
    {
        SafeClear();
        var grid = services.GetRequiredService<GridTradingBot>();
        Console.WriteLine("  Presiona Ctrl+C para detener\n");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        await grid.RunAsync(cts.Token);
        WaitForKey();
    }

    static async Task RunArbitrage(ServiceProvider services)
    {
        SafeClear();
        var arb = services.GetRequiredService<ArbitrageBot>();
        Console.WriteLine("  Presiona Ctrl+C para detener\n");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        await arb.RunAsync(cts.Token);
        WaitForKey();
    }

    static async Task RunAutoCompound(ServiceProvider services)
    {
        SafeClear();
        var compound = services.GetRequiredService<AutoCompoundService>();
        Console.WriteLine("  Presiona Ctrl+C para detener\n");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        await compound.RunAsync(cts.Token);
        WaitForKey();
    }

    static async Task RunAllBotsMenu(ServiceProvider services, List<IStrategy> strategies)
    {
        SafeClear();
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("=== EJECUTAR TODOS LOS BOTS EN PARALELO ===\n");
        Console.ResetColor();

        for (int i = 0; i < strategies.Count; i++)
            Console.WriteLine($"  {i + 1}. {strategies[i].Name}");

        Console.Write("\n  Estrategia para futuros (default 6): ");
        var input = Console.ReadLine();
        var stratIdx = string.IsNullOrEmpty(input) ? 5 : int.Parse(input) - 1;
        if (stratIdx < 0 || stratIdx >= strategies.Count) stratIdx = 5;

        var strategy = strategies[stratIdx];
        await RunAllBotsParallel(services, strategy, services.GetRequiredService<IConfiguration>());
        WaitForKey();
    }

    static async Task RunAllBotsParallel(ServiceProvider services, IStrategy strategy, IConfiguration config)
    {
        var arbEnabled = bool.Parse(config["Arbitrage:Enabled"] ?? "true");

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"\n  Iniciando bots en paralelo...");
        Console.WriteLine($"  - Futuros: {strategy.Name}");
        Console.WriteLine($"  - Grid Trading: BTCUSDT");
        if (arbEnabled)
            Console.WriteLine($"  - Arbitrage: Pares correlacionados");
        else
            Console.WriteLine($"  - Arbitrage: DESHABILITADO");
        Console.WriteLine($"  + Auto-Compound activo");
        Console.WriteLine($"\n  Presiona Ctrl+C para detener todos\n");
        Console.ResetColor();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var tradingBot = services.GetRequiredService<TradingBot>();
        var gridBot = services.GetRequiredService<GridTradingBot>();
        var arbBot = services.GetRequiredService<ArbitrageBot>();
        var compound = services.GetRequiredService<AutoCompoundService>();

        var taskList = new List<Task>
        {
            Task.Run(() => tradingBot.RunLiveAsync(strategy, cts.Token)),
            Task.Run(() => gridBot.RunAsync(cts.Token)),
            Task.Run(() => compound.RunAsync(cts.Token))
        };

        if (arbEnabled)
            taskList.Add(Task.Run(() => arbBot.RunAsync(cts.Token)));

        var tasks = taskList.ToArray();

        await Task.WhenAll(tasks);

        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("\n  === TODOS LOS BOTS DETENIDOS ===");
        Console.ResetColor();
    }

    static async Task RunGridDirect(ServiceProvider services)
    {
        var grid = services.GetRequiredService<GridTradingBot>();
        Console.WriteLine("\n=== GRID TRADING BOT ===");
        Console.WriteLine("Presiona Ctrl+C para detener\n");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        await grid.RunAsync(cts.Token);
    }

    static async Task RunArbDirect(ServiceProvider services)
    {
        var arb = services.GetRequiredService<ArbitrageBot>();
        Console.WriteLine("\n=== ARBITRAGE BOT ===");
        Console.WriteLine("Presiona Ctrl+C para detener\n");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        await arb.RunAsync(cts.Token);
    }

    static async Task RunCompoundDirect(ServiceProvider services)
    {
        var compound = services.GetRequiredService<AutoCompoundService>();
        Console.WriteLine("\n=== AUTO-COMPOUND ===");
        Console.WriteLine("Presiona Ctrl+C para detener\n");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        await compound.RunAsync(cts.Token);
    }

    static async Task RunAllBots(ServiceProvider services, List<IStrategy> strategies)
    {
        var strategy = strategies[5]; // Triple EMA + RSI default
        await RunAllBotsParallel(services, strategy, services.GetRequiredService<IConfiguration>());
    }
}
