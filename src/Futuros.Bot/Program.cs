using Binance.Net.Enums;
using Futuros.Bot.Backtesting;
using Futuros.Bot.Exchange;
using Futuros.Bot.Models;
using Futuros.Bot.Services;
using Futuros.Bot.Strategies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using System.Globalization;
using System.Text.Json;

namespace Futuros.Bot;

class Program
{
    static async Task Main(string[] args)
    {
        // Offline, deterministic recovery tests: no config, Telegram or exchange.
        if (args.FirstOrDefault() == "paper-safety-self-test")
        {
            Environment.ExitCode = PaperSafetySelfTest.Run() ? 0 : 1;
            return;
        }
        if (args.FirstOrDefault() == "opportunity-recovery-self-test")
        {
            Environment.ExitCode = OpportunityRecoverySelfTest.Run() ? 0 : 1;
            return;
        }
        if (args.FirstOrDefault() == "early-momentum-self-test")
        {
            Environment.ExitCode = EarlyMomentumSelfTest.Run() ? 0 : 1;
            return;
        }
        var settingsFile = args.Length > 0 && args[0].EndsWith("-v2", StringComparison.OrdinalIgnoreCase)
            ? "appsettings.v2.json"
            : "appsettings.json";
        var config = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile(settingsFile, optional: false)
            .AddEnvironmentVariables()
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

        await using var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(config)
            .AddLogging(builder =>
            {
                builder.AddConsole();
                builder.AddSerilog(Log.Logger);
                builder.SetMinimumLevel(LogLevel.Information);
            })
            .AddSingleton<BinanceService>()
            .AddSingleton<BacktestService>()
            .AddSingleton<AdvancedBacktestService>()
            .AddSingleton<NotificationService>()
            .AddSingleton<OpportunityScannerService>()
            .AddSingleton<OpportunityPaperBot>()
            .AddSingleton<EarlyMomentumScannerService>()
            .AddSingleton<EarlyMomentumPaperBot>()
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
            new TripleEmaRsiStrategy(),             // EMA(21,55,200) + RSI + ATR + Vol
            new RegimeAnalogStrategy(),             // Régimen + lectura cuantitativa de velas (experimental)
            new CandleGateStrategy(new TripleEmaRsiStrategy()) // Triple EMA filtrada por velas
        };

        // Modo CLI: dotnet run -- backtest-all
        if (args.Length > 0)
        {
            switch (args[0].ToLower())
            {
                case "paper-market-check-v2":
                    var exchangeCheck = services.GetRequiredService<BinanceService>();
                    if (!BinanceService.PaperOnly || exchangeCheck.CanPlaceOrders) throw new InvalidOperationException("PAPER ONLY requerido.");
                    Console.WriteLine($"PAPER public market check: last={await exchangeCheck.GetCurrentPriceAsync("BTCUSDT")}; ask={await exchangeCheck.GetPaperEntryPriceAsync("BTCUSDT", SignalType.Long, .10m, CancellationToken.None)}");
                    return;
                case "backtest-all":
                    await RunAllBacktests(services, strategies, config);
                    return;
                case "backtest-multi":
                    await RunMultiTimeframeBacktest(services, strategies, config);
                    return;
                case "sweep":
                    await RunAdvancedSweep(services, args.Length > 1 ? args[1] : "all");
                    return;
                case "walk-forward":
                case "walkforward":
                    var family = args.Length > 1 ? args[1] : "all";
                    var folds = args.Length > 2 && int.TryParse(args[2], out var parsedFolds)
                        ? parsedFolds
                        : int.Parse(config["Backtest:WalkForwardFolds"] ?? "3");
                    await RunWalkForward(
                        services,
                        family,
                        folds,
                        symbolOverride: args.Length > 3 ? args[3] : null,
                        daysOverride: args.Length > 4 && int.TryParse(args[4], out var walkForwardDays)
                            ? walkForwardDays
                            : null,
                        profileOverride: args.Length > 5 ? args[5] : null);
                    return;
                case "backtest":
                    var idx = args.Length > 1 ? int.Parse(args[1]) - 1 : 0;
                    if (idx >= 0 && idx < strategies.Count)
                        await RunSingleBacktestDirect(
                            services,
                            strategies[idx],
                            config,
                            args.Length > 2 ? args[2] : null,
                            args.Length > 3 && int.TryParse(args[3], out var cliDays) ? cliDays : null);
                    return;
                case "price":
                    await ShowCurrentPrice(services);
                    return;
                case "paper-realtime":
                case "realtime":
                case "live": // alias conservado; siempre ejecuta paper-only
                    var stratIdx = args.Length > 1 ? int.Parse(args[1]) - 1 : 5; // Default: Triple EMA + RSI (#6)
                    if (stratIdx >= 0 && stratIdx < strategies.Count)
                        await RunLiveDirect(services, strategies[stratIdx]);
                    return;
                case "paper-portfolio":
                    await RunPaperPortfolioDirect(services, config);
                    return;
                case "paper-portfolio-v2":
                    await RunPaperPortfolioDirect(services, config);
                    return;
                case "portfolio-backtest":
                    var portfolioDays = args.Length > 1 && int.TryParse(args[1], out var parsedPortfolioDays)
                        ? parsedPortfolioDays
                        : int.Parse(config["Backtest:DaysOfHistory"] ?? "180");
                    await RunPortfolioBacktest(services, config, portfolioDays);
                    return;
                case "portfolio-backtest-v2":
                    var portfolioV2Days = args.Length > 1 && int.TryParse(args[1], out var parsedPortfolioV2Days)
                        ? parsedPortfolioV2Days
                        : int.Parse(config["Backtest:DaysOfHistory"] ?? "180");
                    await RunPortfolioBacktest(services, config, portfolioV2Days);
                    return;
                case "risk-sweep":
                case "portfolio-risk-sweep":
                    var riskDays = args.Length > 1 && int.TryParse(args[1], out var parsedRiskDays)
                        ? parsedRiskDays
                        : int.Parse(config["Backtest:DaysOfHistory"] ?? "180");
                    await RunPortfolioRiskSweep(services, config, riskDays);
                    return;
                case "portfolio-risk-sweep-v2":
                    var riskV2Days = args.Length > 1 && int.TryParse(args[1], out var parsedRiskV2Days)
                        ? parsedRiskV2Days
                        : int.Parse(config["Backtest:DaysOfHistory"] ?? "180");
                    await RunPortfolioRiskSweep(services, config, riskV2Days);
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
                case "self-test":
                    var selfTestOk = await BacktestSelfTest.RunAsync(
                        services.GetRequiredService<BacktestService>(),
                        services.GetRequiredService<AdvancedBacktestService>());
                    if (!selfTestOk) Environment.ExitCode = 1;
                    return;
                case "telegram-test":
                    var telegramOk = await RunTelegramTest(services);
                    if (!telegramOk) Environment.ExitCode = 1;
                    return;
                case "telegram-test-v2":
                    var telegramV2Ok = await RunTelegramTest(services);
                    if (!telegramV2Ok) Environment.ExitCode = 1;
                    return;
                case "realtime-check":
                    var realtimeOk = await RunRealtimeCheck(services, strategies[5]);
                    if (!realtimeOk) Environment.ExitCode = 1;
                    return;
                case "market-read":
                case "candle-read":
                    await RunMarketRead(services);
                    return;
                case "opportunity-scan-v2":
                    await RunOpportunityScan(
                        services,
                        args.Skip(1).Any(arg => arg.Equals("--notify", StringComparison.OrdinalIgnoreCase)));
                    return;
                case "opportunity-paper-v2":
                    await RunOpportunityPaper(services);
                    return;
                case "early-momentum-scan-v2":
                    await RunEarlyMomentumScan(services);
                    return;
                case "early-momentum-paper-v2":
                    await RunEarlyMomentumPaper(services);
                    return;
                case "opportunity-reconcile-v2":
                    await services.GetRequiredService<OpportunityPaperBot>().ReconcileAsync(
                        apply: args.Skip(1).Contains("--apply"), CancellationToken.None);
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
            var paperBal = config["PaperTrading:InitialBalance"] ?? "3000";
            var modeLabel = $"PAPER ONLY | ${paperBal} VIRTUAL";
            Console.WriteLine($"║   {modeLabel,-52}║");
            Console.WriteLine("╚══════════════════════════════════════════════════════╝");
            Console.ResetColor();
            Console.WriteLine();
            Console.WriteLine("  1. Backtest TODAS las estrategias (comparar)");
            Console.WriteLine("  2. Backtest una estrategia especifica");
            Console.WriteLine("  3. Paper trading en tiempo real");
            Console.WriteLine("  4. Grid Trading Bot (spot)");
            Console.WriteLine("  5. Arbitrage Bot (pares correlacionados)");
            Console.WriteLine("  6. Auto-Compound (ganancias -> Earn)");
            Console.WriteLine("  7. TODOS los bots en paralelo");
            Console.WriteLine("  8. Ver precio actual");
            Console.WriteLine("  9. Configuracion actual");
            Console.WriteLine(" 10. Optimizar estrategias (sweep)");
            Console.WriteLine(" 11. Validacion walk-forward");
            Console.WriteLine(" 12. Probar Telegram");
            Console.WriteLine(" 13. Diagnostico de datos en tiempo real");
            Console.WriteLine(" 14. Lectura cuantitativa del mercado y velas");
            Console.WriteLine(" 15. Backtest del portafolio adaptativo");
            Console.WriteLine(" 16. Forward test PAPER del portafolio adaptativo");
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
                case "10":
                    await RunAdvancedSweep(services, "all", waitForKey: true);
                    break;
                case "11":
                    await RunWalkForward(
                        services,
                        "all",
                        int.Parse(config["Backtest:WalkForwardFolds"] ?? "3"),
                        waitForKey: true);
                    break;
                case "12":
                    await RunTelegramTest(services, waitForKey: true);
                    break;
                case "13":
                    await RunRealtimeCheck(services, strategies[5], waitForKey: true);
                    break;
                case "14":
                    await RunMarketRead(services, waitForKey: true);
                    break;
                case "15":
                    await RunPortfolioBacktest(
                        services,
                        config,
                        int.Parse(config["Backtest:DaysOfHistory"] ?? "180"),
                        waitForKey: true);
                    break;
                case "16":
                    await RunPaperPortfolioDirect(services, config);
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
        var symbol = GetBacktestSymbol(config);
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
        var symbol = GetBacktestSymbol(config);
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
        Console.WriteLine("=== PAPER TRADING EN TIEMPO REAL ===\n");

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
        Console.WriteLine($"  Symbol:         {GetBacktestSymbol(config)}");
        Console.WriteLine($"  Market testnet: {config["Binance:UseTestnet"]}");
        Console.WriteLine("  Ejecucion:      PAPER ONLY (forzado por codigo)");
        Console.WriteLine($"  Telegram:       {config["Telegram:Enabled"] ?? "true"}");
        Console.WriteLine($"  Leverage:       {config["Binance:Leverage"]}x");
        Console.WriteLine($"  Simbolos:       {string.Join(", ", config.GetSection("Binance:Symbols").Get<string[]>() ?? [])}");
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

    static async Task RunSingleBacktestDirect(
        ServiceProvider services,
        IStrategy strategy,
        IConfiguration config,
        string? symbolOverride = null,
        int? daysOverride = null)
    {
        var binance = services.GetRequiredService<BinanceService>();
        var backtester = services.GetRequiredService<BacktestService>();
        var symbol = string.IsNullOrWhiteSpace(symbolOverride)
            ? GetBacktestSymbol(config)
            : symbolOverride.Trim().ToUpperInvariant();
        var intervalStr = config["Binance:Interval"] ?? "15m";
        var days = daysOverride is > 0
            ? daysOverride.Value
            : int.Parse(config["Backtest:DaysOfHistory"] ?? "30");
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
        var symbol = GetBacktestSymbol(config);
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

        Console.WriteLine($"\n=== PAPER TRADING EN TIEMPO REAL ===");
        Console.WriteLine($"Estrategia: {strategy.Name}");
        Console.WriteLine($"Presiona Ctrl+C para detener\n");

        using var cts = new CancellationTokenSource();

        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            Console.WriteLine("\n  Deteniendo bot (guardando estado)...");
            if (!cts.IsCancellationRequested)
                cts.Cancel();
        };

        EventHandler processExitHandler = (_, _) =>
        {
            if (!cts.IsCancellationRequested)
            {
                Console.WriteLine("\n  SIGTERM recibido, deteniendo...");
                cts.Cancel();
            }
        };

        Console.CancelKeyPress += cancelHandler;
        AppDomain.CurrentDomain.ProcessExit += processExitHandler;
        try
        {
            await bot.RunLiveAsync(strategy, cts.Token);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            AppDomain.CurrentDomain.ProcessExit -= processExitHandler;
        }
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

    static async Task RunAdvancedSweep(
        ServiceProvider services,
        string family,
        bool waitForKey = false)
    {
        var config = services.GetRequiredService<IConfiguration>();
        var binance = services.GetRequiredService<BinanceService>();
        var backtester = services.GetRequiredService<BacktestService>();
        var advanced = services.GetRequiredService<AdvancedBacktestService>();
        var symbol = GetBacktestSymbol(config);
        var intervalText = config["Binance:Interval"] ?? "15m";
        var days = int.Parse(config["Backtest:DaysOfHistory"] ?? "30");
        var initialBalance = decimal.Parse(config["Backtest:InitialBalance"] ?? "1000");
        var candidates = StrategyCatalog.CreateCandidates(family);

        if (candidates.Count == 0)
        {
            Console.WriteLine($"Familia desconocida: {family}");
            Console.WriteLine("Usa: all, ema, rsi, bollinger, macd, supertrend o triple.");
            return;
        }

        Console.WriteLine("\n=== OPTIMIZACION ROBUSTA (SWEEP) ===");
        Console.WriteLine($"Mercado: {symbol} | {intervalText} | {days} dias");
        Console.WriteLine($"Familia: {family} | Variantes: {candidates.Count}");
        Console.WriteLine("Descargando velas publicas de Binance Futures...");

        var candles = await binance.GetHistoricalKlinesAsync(
            symbol,
            binance.ParseInterval(intervalText),
            DateTime.UtcNow.AddDays(-days));
        if (candles.Count == 0)
        {
            Console.WriteLine("No se pudieron obtener datos historicos.");
            return;
        }

        var options = backtester.CreateOptions(initialBalance);
        var profiles = StrategyCatalog.CreateProfiles(options);
        Console.WriteLine($"Velas: {candles.Count} | Simulaciones: {candidates.Count * profiles.Count}\n");

        var results = await advanced.RunSweepAsync(candidates, profiles, candles);
        PrintOptimizationTable(results.Take(10).ToList());

        var reportDirectory = Path.Combine(AppContext.BaseDirectory, "reports");
        var path = await BacktestReportExporter.SaveSweepAsync(
            reportDirectory,
            symbol,
            intervalText,
            results);
        Console.WriteLine($"\nReporte JSON: {path}");
        if (results.Count > 0)
            Console.WriteLine($"Mejor: {results[0].Candidate.Description} / {results[0].Profile.Id} (score {results[0].Score:F3})");

        if (waitForKey) WaitForKey();
    }

    static async Task RunWalkForward(
        ServiceProvider services,
        string family,
        int folds,
        bool waitForKey = false,
        string? symbolOverride = null,
        int? daysOverride = null,
        string? profileOverride = null)
    {
        var config = services.GetRequiredService<IConfiguration>();
        var binance = services.GetRequiredService<BinanceService>();
        var backtester = services.GetRequiredService<BacktestService>();
        var advanced = services.GetRequiredService<AdvancedBacktestService>();
        var symbol = string.IsNullOrWhiteSpace(symbolOverride)
            ? GetBacktestSymbol(config)
            : symbolOverride.Trim().ToUpperInvariant();
        var intervalText = config["Binance:Interval"] ?? "15m";
        var days = daysOverride is > 0
            ? daysOverride.Value
            : int.Parse(config["Backtest:DaysOfHistory"] ?? "30");
        var initialBalance = decimal.Parse(config["Backtest:InitialBalance"] ?? "1000");
        var candidates = StrategyCatalog.CreateCandidates(family);

        if (candidates.Count == 0)
        {
            Console.WriteLine($"Familia desconocida: {family}");
            Console.WriteLine("Usa: all, ema, rsi, bollinger, macd, supertrend o triple.");
            return;
        }

        Console.WriteLine("\n=== VALIDACION WALK-FORWARD ===");
        Console.WriteLine($"Mercado: {symbol} | {intervalText} | {days} dias | Folds: {folds}");
        Console.WriteLine("Cada fold optimiza solo en train y valida despues en datos no vistos.");
        Console.WriteLine("Descargando velas publicas de Binance Futures...");

        var candles = await binance.GetHistoricalKlinesAsync(
            symbol,
            binance.ParseInterval(intervalText),
            DateTime.UtcNow.AddDays(-days));
        if (candles.Count == 0)
        {
            Console.WriteLine("No se pudieron obtener datos historicos.");
            return;
        }

        var options = backtester.CreateOptions(initialBalance);
        var allProfiles = StrategyCatalog.CreateProfiles(options);
        var profiles = string.IsNullOrWhiteSpace(profileOverride)
            ? allProfiles
            : allProfiles
                .Where(p => p.Id.Equals(profileOverride.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();
        if (profiles.Count == 0)
        {
            Console.WriteLine($"Perfil desconocido: {profileOverride}");
            Console.WriteLine($"Usa: {string.Join(", ", allProfiles.Select(p => p.Id))}.");
            return;
        }
        var report = await advanced.RunWalkForwardAsync(candidates, profiles, candles, folds);

        Console.WriteLine();
        Console.WriteLine("  # | Train -> Test             | Estrategia       | PF train | PF test | Ret test | DD test | Veredicto");
        Console.WriteLine("  " + new string('-', 108));
        foreach (var fold in report.Folds)
        {
            Console.ForegroundColor = fold.Verdict switch
            {
                "Robusto" => ConsoleColor.Green,
                "Moderado" => ConsoleColor.Yellow,
                _ => ConsoleColor.Red
            };
            Console.WriteLine(
                $" {fold.Fold,2} | {fold.TrainStart:MM-dd}->{fold.TestEnd:MM-dd} | " +
                $"{fold.CandidateId,-16} | {fold.TrainResult.ProfitFactor,8:F2} | " +
                $"{fold.TestResult.ProfitFactor,7:F2} | {fold.TestResult.TotalPnlPercent,7:F2}% | " +
                $"{fold.TestResult.MaxDrawdown,6:F2}% | {fold.Verdict}");
            Console.ResetColor();
        }

        Console.WriteLine($"\nOOS promedio: {report.AverageOutOfSampleReturn:F2}% | PF: {report.AverageOutOfSampleProfitFactor:F2}");
        Console.WriteLine($"Robustos: {report.RobustFolds} | Moderados: {report.ModerateFolds} | Sobreajuste: {report.OverfitFolds}");
        Console.WriteLine(report.IsRobust
            ? "VEREDICTO: configuracion consistente fuera de muestra."
            : "VEREDICTO: no promover a real; requiere mas datos o ajustes.");

        var reportDirectory = Path.Combine(AppContext.BaseDirectory, "reports");
        var path = await BacktestReportExporter.SaveWalkForwardAsync(
            reportDirectory,
            symbol,
            intervalText,
            report);
        Console.WriteLine($"Reporte JSON: {path}");

        if (waitForKey) WaitForKey();
    }

    static void PrintOptimizationTable(IReadOnlyList<OptimizationResult> results)
    {
        Console.WriteLine("  # | Estrategia         | Perfil    | Trades |    WR | Retorno |    PF |    DD | Sharpe | Sortino | Score");
        Console.WriteLine("  " + new string('-', 109));
        for (var i = 0; i < results.Count; i++)
        {
            var item = results[i];
            var result = item.Result;
            Console.ForegroundColor = result.TotalPnlPercent >= 0 ? ConsoleColor.Green : ConsoleColor.Red;
            Console.WriteLine(
                $" {i + 1,2} | {item.Candidate.Id,-18} | {item.Profile.Id,-9} | {result.TotalTrades,6} | " +
                $"{result.WinRate,5:F1}% | {result.TotalPnlPercent,6:F2}% | {result.ProfitFactor,5:F2} | " +
                $"{result.MaxDrawdown,5:F2}% | {result.SharpeRatio,6:F2} | {result.SortinoRatio,7:F2} | {item.Score,6:F3}");
            Console.ResetColor();
        }
    }

    static string GetBacktestSymbol(IConfiguration config) =>
        config["Backtest:Symbol"] ??
        config["Binance:Symbol"] ??
        config["Binance:Symbols:0"] ??
        "BTCUSDT";

    static async Task<bool> RunTelegramTest(ServiceProvider services, bool waitForKey = false)
    {
        Console.WriteLine("\n=== PRUEBA TELEGRAM ===");
        var notifications = services.GetRequiredService<NotificationService>();
        var result = await notifications.TestTelegramAsync();
        Console.ForegroundColor = result.Success ? ConsoleColor.Green : ConsoleColor.Red;
        Console.WriteLine(result.Success ? "TELEGRAM: OK" : "TELEGRAM: FALLO");
        Console.ResetColor();
        Console.WriteLine($"  {result.Message}");
        if (result.Success && !string.IsNullOrWhiteSpace(result.BotUsername))
            Console.WriteLine($"  Bot: @{result.BotUsername}");
        if (waitForKey) WaitForKey();
        return result.Success;
    }

    static async Task<bool> RunRealtimeCheck(
        ServiceProvider services,
        IStrategy strategy,
        bool waitForKey = false)
    {
        Console.WriteLine("\n=== DIAGNOSTICO PAPER EN TIEMPO REAL ===");
        Console.WriteLine("Solo lectura: no crea posiciones ni modifica el estado.\n");

        var notifications = services.GetRequiredService<NotificationService>();
        var telegram = await notifications.TestTelegramAsync();
        if (!telegram.Success)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Telegram: FALLO - {telegram.Message}");
            Console.ResetColor();
            if (notifications.TelegramRequired)
            {
                if (waitForKey) WaitForKey();
                return false;
            }
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"Telegram: OK (@{telegram.BotUsername})");
            Console.ResetColor();
        }

        var config = services.GetRequiredService<IConfiguration>();
        var binance = services.GetRequiredService<BinanceService>();
        var intervalText = config["Binance:Interval"] ?? "5m";
        var interval = binance.ParseInterval(intervalText);
        var failures = 0;

        foreach (var symbol in binance.GetSymbols())
        {
            var marketCandles = await binance.GetKlinesAsync(symbol, interval, 250);
            if (marketCandles.Count < 211)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"{symbol,-10} FALLO ({marketCandles.Count}/211 velas)");
                Console.ResetColor();
                failures++;
                continue;
            }

            var closedCandles = marketCandles.Take(marketCandles.Count - 1).ToList();
            var signal = strategy.Evaluate(closedCandles, null);
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine(
                $"{symbol,-10} OK | ${marketCandles[^1].Close,12:F4} | " +
                $"Ultima cerrada: {closedCandles[^1].OpenTime:u} | Señal: {signal.Signal}");
            Console.ResetColor();
        }

        var success = failures == 0 && BinanceService.PaperOnly && !binance.CanPlaceOrders;
        Console.WriteLine();
        Console.ForegroundColor = success ? ConsoleColor.Green : ConsoleColor.Red;
        Console.WriteLine(success
            ? "REALTIME CHECK: OK | PAPER ONLY confirmado"
            : $"REALTIME CHECK: FALLO | símbolos con error: {failures}");
        Console.ResetColor();
        if (waitForKey) WaitForKey();
        return success;
    }

    static async Task RunMarketRead(ServiceProvider services, bool waitForKey = false)
    {
        Console.WriteLine("\n=== LECTURA CUANTITATIVA DE VELAS Y RÉGIMEN ===");
        Console.WriteLine("Estimación por analogías históricas; no es una promesa de rendimiento.\n");

        var config = services.GetRequiredService<IConfiguration>();
        var binance = services.GetRequiredService<BinanceService>();
        var intervalText = config["Binance:Interval"] ?? "1h";
        var interval = binance.ParseInterval(intervalText);
        var strategy = new RegimeAnalogStrategy();

        Console.WriteLine(
            "  {0,-10} {1,-9} {2,6} {3,7} {4,7} {5,7} {6,7} {7,-18} {8,-10}",
            "Símbolo", "Régimen", "ADX", "ATR%", "VolRel", "P(alza)", "E[r]%", "Vela", "Acción");
        Console.WriteLine("  " + new string('-', 100));

        foreach (var symbol in binance.GetSymbols())
        {
            var marketCandles = await binance.GetKlinesAsync(symbol, interval, 700);
            if (marketCandles.Count < 231)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"  {symbol,-10} datos insuficientes ({marketCandles.Count}/231)");
                Console.ResetColor();
                continue;
            }

            // Binance incluye la vela aún abierta. Nunca se usa para decidir.
            var closedCandles = marketCandles.Take(marketCandles.Count - 1).ToList();
            var reading = CandleMarketAnalyzer.Analyze(closedCandles);
            var signal = strategy.Evaluate(closedCandles, null);
            var regime = reading.Regime switch
            {
                MarketRegime.BullishTrend => "ALCISTA",
                MarketRegime.BearishTrend => "BAJISTA",
                _ => "NEUTRAL"
            };

            Console.ForegroundColor = signal.Signal switch
            {
                SignalType.Long => ConsoleColor.Green,
                SignalType.Short => ConsoleColor.Red,
                _ => ConsoleColor.Gray
            };
            Console.WriteLine(
                $"  {symbol,-10} {regime,-9} {reading.Adx,6:F1} {reading.AtrPercent,7:F2} " +
                $"{reading.RelativeVolume,7:F2} {reading.BullishProbability,7:P1} " +
                $"{reading.ExpectedReturnPercent,7:F3} {reading.Pattern,-18} {signal.Signal,-10}");
            Console.ResetColor();

            if (signal.Signal != SignalType.None)
                Console.WriteLine($"    Motivo: {signal.Reason}");
        }

        Console.WriteLine("\n  Regla de seguridad: mercado neutral, sobreextensión o evidencia débil = no operar.");
        if (waitForKey) WaitForKey();
    }

    static async Task RunPortfolioBacktest(
        ServiceProvider services,
        IConfiguration config,
        int days,
        bool waitForKey = false)
    {
        if (days <= 0) throw new ArgumentOutOfRangeException(nameof(days));

        Console.WriteLine($"\n=== BACKTEST PORTAFOLIO ADAPTATIVO | {days} DÍAS ===\n");
        var binance = services.GetRequiredService<BinanceService>();
        var backtester = services.GetRequiredService<BacktestService>();
        var symbols = binance.GetSymbols();
        var portfolio = CreatePaperPortfolio(config, symbols);
        var active = portfolio.Where(pair => pair.Value is not NoTradeStrategy).ToList();
        var initialBalance = decimal.Parse(config["Backtest:InitialBalance"] ?? "1000");
        var allocation = active.Count > 0 ? initialBalance / active.Count : 0;
        var intervalText = config["Binance:Interval"] ?? "1h";
        var interval = binance.ParseInterval(intervalText);
        decimal finalBalance = 0;

        foreach (var (symbol, strategy) in portfolio)
        {
            if (strategy is NoTradeStrategy)
            {
                Console.WriteLine($"  {symbol,-10} OBSERVE ONLY | sin ventaja estable en ventanas recientes");
                continue;
            }

            var candles = await binance.GetHistoricalKlinesAsync(
                symbol,
                interval,
                DateTime.UtcNow.AddDays(-days));
            if (candles.Count == 0)
            {
                Console.WriteLine($"  {symbol,-10} ERROR: sin datos");
                continue;
            }

            var result = backtester.RunBacktest(strategy, candles, allocation);
            finalBalance += result.FinalBalance;
            Console.ForegroundColor = result.TotalPnlPercent >= 0 ? ConsoleColor.Green : ConsoleColor.Red;
            Console.WriteLine(
                $"  {symbol,-10} {strategy.Name,-28} | PnL {result.TotalPnlPercent,7:F2}% | " +
                $"PF {result.ProfitFactor,5:F2} | DD {result.MaxDrawdown,6:F2}% | Trades {result.TotalTrades,3}");
            Console.ResetColor();
        }

        var combinedReturn = initialBalance > 0
            ? (finalBalance - initialBalance) / initialBalance * 100m
            : 0;
        Console.ForegroundColor = combinedReturn >= 0 ? ConsoleColor.Green : ConsoleColor.Red;
        Console.WriteLine($"\n  Capital: ${initialBalance:F2} -> ${finalBalance:F2} | Retorno combinado: {combinedReturn:F2}%");
        Console.ResetColor();
        Console.WriteLine("  Nota: combina subcuentas iguales; el forward test aplica además el límite global de posiciones.");
        if (waitForKey) WaitForKey();
    }

    static async Task RunPortfolioRiskSweep(
        ServiceProvider services,
        IConfiguration config,
        int days)
    {
        if (days <= 0) throw new ArgumentOutOfRangeException(nameof(days));

        var binance = services.GetRequiredService<BinanceService>();
        var backtester = services.GetRequiredService<BacktestService>();
        var portfolio = CreatePaperPortfolio(config, binance.GetSymbols());
        var active = portfolio.Where(pair => pair.Value is not NoTradeStrategy).ToList();
        if (active.Count == 0)
        {
            Console.WriteLine("La cartera no tiene estrategias activas.");
            return;
        }

        var initialBalance = GetConfigDecimal(
            config,
            "PaperTrading:InitialBalance",
            GetConfigDecimal(config, "Backtest:InitialBalance", 1000m));
        var allocation = initialBalance / active.Count;
        var intervalText = config["Binance:Interval"] ?? "1h";
        var interval = binance.ParseInterval(intervalText);
        var legs = new List<PortfolioBacktestLeg>();

        Console.WriteLine($"\n=== BARRIDO DE RIESGO CARTERA | {days} DÍAS | {active.Count} ACTIVOS ===");
        Console.WriteLine("Descargando velas públicas de Binance Futures...");
        foreach (var (symbol, strategy) in active)
        {
            var candles = await binance.GetHistoricalKlinesAsync(
                symbol,
                interval,
                DateTime.UtcNow.AddDays(-days));
            if (candles.Count == 0)
                throw new InvalidOperationException($"No se obtuvieron velas para {symbol}.");

            var options = backtester.CreateOptions(allocation) with
            {
                StopLossPercent = GetSymbolConfigDecimal(config, symbol, "StopLossPercent", 8m),
                TakeProfitPercent = GetSymbolConfigDecimal(config, symbol, "TakeProfitPercent", 15m),
                TrailingStopPercent = GetSymbolConfigDecimal(config, symbol, "TrailingStopPercent", 4m),
                TrailingActivationPercent = GetSymbolConfigDecimal(
                    config,
                    symbol,
                    "TrailingActivationPercent",
                    8m)
            };
            legs.Add(new PortfolioBacktestLeg(symbol, strategy, candles, options));
        }

        decimal[] riskLevels = [10m, 7.5m, 5m, 4m, 3m, 2.5m, 2m, 1.75m, 1.5m, 1.25m, 1m, 0.75m, 0.5m, 0.25m];
        var analyzer = new PortfolioRiskSweepService(backtester);
        var results = analyzer.Run(legs, riskLevels, initialBalance);

        Console.WriteLine();
        Console.WriteLine(" Riesgo | Riesgo stop total | Retorno |    PF |    DD | Ret/DD | Peor activo | Trades | Máx pos | Score");
        Console.WriteLine(" " + new string('-', 105));
        foreach (var result in results)
        {
            Console.WriteLine(
                $" {result.RequestedRiskPerTradePercent,5:F2}% | {result.EffectiveStopRiskPercent,16:F2}% | " +
                $"{result.TotalReturnPercent,6:F2}% | {result.ProfitFactor,5:F2} | {result.MaxDrawdown,5:F2}% | " +
                $"{result.ReturnToDrawdown,6:F2} | {result.WorstLegReturnPercent,9:F2}% | " +
                $"{result.TotalTrades,6} | {result.MaximumConcurrentPositions,7} | {result.Score,6:F2}");
        }

        var eligible = results
            .Where(result => result.TotalReturnPercent > 0 && result.ProfitFactor >= 1m &&
                result.MaxDrawdown <= 20m && result.WorstLegReturnPercent > -25m)
            .OrderByDescending(result => result.TotalReturnPercent)
            .ThenByDescending(result => result.ReturnToDrawdown)
            .ThenBy(result => result.RequestedRiskPerTradePercent)
            .ToList();
        var best = eligible.FirstOrDefault() ?? results
            .OrderByDescending(result => result.Score)
            .ThenBy(result => result.RequestedRiskPerTradePercent)
            .First();

        Console.WriteLine(
            $"\nSeleccionado por mayor retorno con PF>=1 y DD<=20%: {best.RequestedRiskPerTradePercent:F2}% " +
            $"(ret {best.TotalReturnPercent:F2}%, DD {best.MaxDrawdown:F2}%, PF {best.ProfitFactor:F2}).");
        Console.WriteLine("Riesgo stop total = pérdida teórica si todas las posiciones alcanzan SL; respeta 100% de margen compartido.");

        var reportDirectory = Path.Combine(AppContext.BaseDirectory, "reports");
        Directory.CreateDirectory(reportDirectory);
        var reportPath = Path.Combine(
            reportDirectory,
            $"risk-sweep-portfolio-{days}d-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
        await File.WriteAllTextAsync(
            reportPath,
            JsonSerializer.Serialize(new
            {
                GeneratedAtUtc = DateTime.UtcNow,
                Days = days,
                InitialBalance = initialBalance,
                Symbols = legs.Select(leg => leg.Symbol).ToList(),
                SelectedRiskPercent = best.RequestedRiskPerTradePercent,
                Results = results
            }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Reporte JSON: {reportPath}");
    }

    static decimal GetSymbolConfigDecimal(
        IConfiguration config,
        string symbol,
        string setting,
        decimal fallback) =>
        GetConfigDecimal(config, $"RiskManagement:SymbolOverrides:{symbol}:{setting}", fallback);

    static decimal GetConfigDecimal(IConfiguration config, string key, decimal fallback)
    {
        var raw = config[key];
        return decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ||
               decimal.TryParse(raw, NumberStyles.Number, CultureInfo.CurrentCulture, out value)
            ? value
            : fallback;
    }

    static async Task RunOpportunityScan(ServiceProvider services, bool notifyTelegram)
    {
        var scanner = services.GetRequiredService<OpportunityScannerService>();
        var report = await scanner.ScanAsync(notifyTelegram);

        Console.WriteLine($"\n=== ESCÁNER DINÁMICO BINANCE FUTURES | {report.GeneratedAtUtc:u} ===");
        Console.WriteLine($"Contratos líquidos: {report.FuturesEvaluated} | Analizados en detalle: {report.DetailedCandidates}");
        Console.WriteLine("Símbolo     Clase                           24h      4h    RSI    Vol   Funding    Base   Score");
        Console.WriteLine(new string('-', 104));
        foreach (var candidate in report.Candidates)
        {
            Console.ForegroundColor = candidate.Classification.StartsWith("OPORTUNIDAD", StringComparison.Ordinal)
                ? ConsoleColor.Green
                : candidate.Classification.StartsWith("EXTENDIDA", StringComparison.Ordinal)
                    ? ConsoleColor.Yellow
                    : ConsoleColor.Gray;
            Console.WriteLine(
                $"{candidate.Symbol,-11} {candidate.Classification,-30} " +
                $"{candidate.Change24hPercent,7:+0.0;-0.0;0.0}% {candidate.Return4hPercent,7:+0.0;-0.0;0.0}% " +
                $"{candidate.Rsi14,6:F1} {candidate.RelativeVolume,6:F2}x " +
                $"{candidate.FundingPercent,8:+0.000;-0.000;0.000}% " +
                $"{candidate.MarkIndexBasisPercent,7:+0.00;-0.00;0.00}% {candidate.Score,7:F1}");
            Console.ResetColor();
        }
        Console.WriteLine("\nSolo lectura y alertas: este escáner nunca abre órdenes ni posiciones paper.");
    }

    static async Task RunOpportunityPaper(ServiceProvider services)
    {
        var bot = services.GetRequiredService<OpportunityPaperBot>();
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };
        await bot.RunAsync(cts.Token);
    }

    static async Task RunEarlyMomentumScan(ServiceProvider services)
    {
        var observations = await services.GetRequiredService<EarlyMomentumScannerService>()
            .ScanAsync(CancellationToken.None);
        Console.WriteLine($"\n=== MOMENTUM TEMPRANO 15m | {DateTime.UtcNow:u} ===");
        Console.WriteLine("Símbolo       Setup Conf.    24h      1h     15m    RSI    Vol      OI USD   Score");
        Console.WriteLine(new string('-', 92));
        foreach (var item in observations.Take(20))
            Console.WriteLine($"{item.Symbol,-12} {(item.IsSetup ? "sí" : "no"),5} {(item.IsTechnicalConfirmation ? "sí" : "no"),5} " +
                $"{item.Change24h,7:F1}% {item.Return1h,7:F1}% {item.Return15m,7:F1}% " +
                $"{item.Rsi14,6:F1} {item.RelativeVolume,6:F2}x {item.OpenInterestUsd,11:F0} {item.Score,7:F1}");
        Console.WriteLine("\nSolo lectura. La entrada PAPER exige una segunda vela y crecimiento de interés abierto.");
    }

    static async Task RunEarlyMomentumPaper(ServiceProvider services)
    {
        var bot = services.GetRequiredService<EarlyMomentumPaperBot>();
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };
        await bot.RunAsync(cts.Token);
    }

    static async Task RunPaperPortfolioDirect(ServiceProvider services, IConfiguration config)
    {
        var bot = services.GetRequiredService<TradingBot>();
        var binance = services.GetRequiredService<BinanceService>();
        var portfolio = CreatePaperPortfolio(config, binance.GetSymbols());

        Console.WriteLine("\n=== FORWARD TEST PAPER | PORTAFOLIO ADAPTATIVO ===");
        foreach (var (symbol, strategy) in portfolio)
            Console.WriteLine($"  {symbol,-10} {strategy.Name} - {strategy.Description}");
        Console.WriteLine("\nCtrl+C detiene el proceso y genera el reporte final.\n");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        await bot.RunPortfolioAsync(portfolio, cts.Token);
    }

    static IReadOnlyDictionary<string, IStrategy> CreatePaperPortfolio(
        IConfiguration config,
        IEnumerable<string> symbols)
    {
        var currentDefaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["BTCUSDT"] = "triple",
            ["ETHUSDT"] = "off",
            ["BNBUSDT"] = "off",
            ["SOLUSDT"] = "triple",
            ["XRPUSDT"] = "off"
        };
        var result = new Dictionary<string, IStrategy>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawSymbol in symbols)
        {
            var symbol = rawSymbol.ToUpperInvariant();
            var configured = config[$"PaperTrading:SymbolStrategies:{symbol}"];
            var strategyId = (configured ?? currentDefaults.GetValueOrDefault(symbol, "off"))
                .Trim()
                .ToLowerInvariant();
            result[symbol] = strategyId switch
            {
                "triple" => new TripleEmaRsiStrategy(),
                "active-9-34" => new ActiveTrendStrategy(9, 34, 18m, 0.5m, 1m, 1.4m),
                "active-13-34" => new ActiveTrendStrategy(13, 34, 18m, 0.6m, 2m, 1.35m),
                "active-13-55" => new ActiveTrendStrategy(13, 55, 20m, 0.6m, 2m, 1.30m),
                "active-21-55" => new ActiveTrendStrategy(21, 55, 20m, 0.7m, 3m, 1.25m),
                "supertrend" => new SupertrendStrategy(14, 3.5),
                "ema" => new EmaCrossoverStrategy(13, 34),
                "ema-9-21" => new EmaCrossoverStrategy(9, 21),
                "ema-13-34" => new EmaCrossoverStrategy(13, 34),
                "ema-21-55" => new EmaCrossoverStrategy(21, 55),
                "triple-v2-4h" => new FourHourConfirmationStrategy(
                    new DirectionalStrengthGateStrategy(
                        new TripleEmaRsiStrategy(),
                        minimumAdx: 20m)),
                "ema-9-21-v2-4h" => new FourHourConfirmationStrategy(
                    new DirectionalStrengthGateStrategy(
                        new EmaCrossoverStrategy(9, 21),
                        minimumAdx: 23m),
                    minimumDirectionalProbability: 0.52m,
                    minimumExpectedReturnPercent: 0.05m,
                    minimumAdx: 18m,
                    requireAlignedRegime: true),
                "macd" => new MacdStrategy(12, 26, 9),
                "rsi-7-25-75" => new RsiStrategy(7, 25, 75),
                "triple-candle-gate" => new CandleGateStrategy(new TripleEmaRsiStrategy()),
                "supertrend-candle-gate" => new CandleGateStrategy(new SupertrendStrategy(14, 3.5)),
                "off" or "observe" or "none" => new NoTradeStrategy("Sin ventaja estable en 60/180 días"),
                _ => throw new InvalidOperationException(
                    $"PaperTrading:SymbolStrategies:{symbol} contiene '{strategyId}', que no es válido.")
            };
        }

        return result;
    }
}
