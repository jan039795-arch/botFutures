using Binance.Net.Enums;
using Futuros.Bot.Exchange;
using Futuros.Bot.Models;
using Futuros.Bot.Strategies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Skender.Stock.Indicators;

namespace Futuros.Bot.Services;

public class SymbolPosition
{
    public string Symbol { get; set; } = "";
    public SignalType? Direction { get; set; }
    public decimal EntryPrice { get; set; }
    public DateTime EntryTime { get; set; }
    public decimal PeakPnl { get; set; }
    public decimal Quantity { get; set; }
    public decimal MarginUsed { get; set; }
    public decimal DynamicSL { get; set; } // SL dinámico basado en ATR
    public int CooldownRemaining { get; set; } // Velas de espera después de cerrar
}

public class PaperTrade
{
    public string Symbol { get; set; } = "";
    public string Direction { get; set; } = "";
    public decimal EntryPrice { get; set; }
    public decimal ExitPrice { get; set; }
    public DateTime EntryTime { get; set; }
    public DateTime ExitTime { get; set; }
    public decimal Quantity { get; set; }
    public decimal PnlPercent { get; set; }
    public decimal PnlAbsolute { get; set; }
    public string ExitReason { get; set; } = "";
    public decimal BalanceAfter { get; set; }
}

public class TradingBot
{
    private readonly BinanceService _binance;
    private readonly NotificationService _notifications;
    private readonly ILogger<TradingBot> _logger;
    private readonly IConfiguration _config;
    private readonly Dictionary<string, SymbolPosition> _positions = new();
    private readonly List<PaperTrade> _tradeHistory = new();
    private int _totalTrades;
    private int _wins;
    private decimal _totalPnl;

    // Paper trading
    private bool _paperMode;
    private decimal _paperBalance;
    private decimal _paperInitialBalance;
    private decimal _riskPerTrade;
    private decimal _peakBalance;
    private decimal _maxDrawdown;

    // Persistencia y journal
    private TradeJournal? _journal;
    private BotStateManager? _stateManager;
    private string _strategyName = "";

    public TradingBot(BinanceService binance, NotificationService notifications,
        IConfiguration config, ILogger<TradingBot> logger)
    {
        _binance = binance;
        _notifications = notifications;
        _config = config;
        _logger = logger;
    }

    public async Task RunLiveAsync(IStrategy strategy, CancellationToken ct)
    {
        var symbols = _binance.GetSymbols();
        var intervalStr = _config["Binance:Interval"] ?? "5m";
        var interval = _binance.ParseInterval(intervalStr);
        var stopLoss = decimal.Parse(_config["RiskManagement:StopLossPercent"] ?? "8.0");
        var takeProfit = decimal.Parse(_config["RiskManagement:TakeProfitPercent"] ?? "15.0");
        var trailingStop = decimal.Parse(_config["RiskManagement:TrailingStopPercent"] ?? "4.0");
        var trailingActivation = decimal.Parse(_config["RiskManagement:TrailingActivationPercent"] ?? "8.0");
        var maxPositions = int.Parse(_config["RiskManagement:MaxOpenPositions"] ?? "3");
        var leverage = int.Parse(_config["Binance:Leverage"] ?? "10");
        var feePercent = decimal.Parse(_config["RiskManagement:FeePercent"] ?? "0.04");
        var maxDailyLoss = decimal.Parse(_config["RiskManagement:MaxDailyLoss"] ?? "10.0");
        var cooldownCandles = int.Parse(_config["RiskManagement:CooldownCandles"] ?? "3");

        // Paper trading config
        _paperMode = bool.Parse(_config["PaperTrading:Enabled"] ?? "false");
        _paperInitialBalance = decimal.Parse(_config["PaperTrading:InitialBalance"] ?? "1100");
        _paperBalance = _paperInitialBalance;
        _peakBalance = _paperBalance;
        _riskPerTrade = decimal.Parse(_config["PaperTrading:RiskPerTrade"] ?? "5");
        _strategyName = strategy.Name;

        // Inicializar persistencia y journal
        var dataDir = Path.Combine(AppContext.BaseDirectory, "data");
        _journal = new TradeJournal(dataDir, _logger);
        _stateManager = new BotStateManager(dataDir, _logger);

        // Intentar restaurar estado anterior
        var savedState = _stateManager.Load();
        if (savedState != null)
        {
            _paperBalance = savedState.Balance;
            _peakBalance = savedState.PeakBalance;
            _maxDrawdown = savedState.MaxDrawdown;
            _totalTrades = savedState.TotalTrades;
            _wins = savedState.Wins;
            _totalPnl = savedState.TotalPnl;
            _tradeHistory.AddRange(savedState.TradeHistory);

            _logger.LogInformation("=== ESTADO RESTAURADO === Balance: ${Balance:F2} | Trades: {W}/{T} | DD: {DD:F2}%",
                _paperBalance, _wins, _totalTrades, _maxDrawdown);
        }

        var mode = _paperMode ? "PAPER TRADING" : "LIVE";

        _logger.LogInformation("=== Bot Multi-Symbol iniciado [{Mode}] ===", mode);
        _logger.LogInformation("Estrategia: {Strategy}", strategy.Name);
        _logger.LogInformation("Symbols: {Symbols}", string.Join(", ", symbols));
        _logger.LogInformation("Intervalo: {Interval} | Leverage: {Leverage}x | Max posiciones: {Max}",
            intervalStr, leverage, maxPositions);
        _logger.LogInformation("SL: {SL}% | TP: {TP}% | Trailing: {TS}% (activa: {TA}%) | Cooldown: {CD} velas",
            stopLoss, takeProfit, trailingStop, trailingActivation, cooldownCandles);

        if (_paperMode)
        {
            _logger.LogInformation("Balance inicial: ${Balance:F2} | Riesgo/trade: {Risk}% | Fee: {Fee}%",
                _paperBalance, _riskPerTrade, feePercent);

            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"\n  *** MODO PAPER TRADING - Sin ordenes reales ***");
            Console.WriteLine($"  Balance virtual: ${_paperBalance:F2}");
            Console.WriteLine($"  Riesgo por trade: {_riskPerTrade}% del balance");
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine($"  (Precios reales de Binance, ordenes simuladas)\n");
            Console.ResetColor();
        }

        _notifications.SendAlert($"Bot {mode} Iniciado",
            $"{strategy.Name} | {string.Join(", ", symbols)} | {leverage}x | Balance: ${_paperBalance:F2}");

        // Configurar leverage y posiciones
        foreach (var symbol in symbols)
        {
            if (!_paperMode)
                await _binance.SetLeverageAsync(symbol);
            _positions[symbol] = new SymbolPosition { Symbol = symbol };
        }

        // Restaurar posiciones del estado guardado
        if (savedState != null)
        {
            foreach (var ps in savedState.Positions.Where(p => p.Direction != null))
            {
                if (_positions.TryGetValue(ps.Symbol, out var pos))
                {
                    pos.Direction = Enum.Parse<SignalType>(ps.Direction!);
                    pos.EntryPrice = ps.EntryPrice;
                    pos.EntryTime = ps.EntryTime;
                    pos.PeakPnl = ps.PeakPnl;
                    pos.Quantity = ps.Quantity;
                    pos.MarginUsed = ps.MarginUsed;
                    pos.DynamicSL = ps.DynamicSL;
                    pos.CooldownRemaining = ps.CooldownRemaining;

                    _logger.LogInformation("[{Symbol}] Posicion restaurada: {Dir} @ {Price:F2}",
                        ps.Symbol, ps.Direction, ps.EntryPrice);
                }
            }
        }

        // Manejar SIGTERM para graceful shutdown en AWS
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            _logger.LogWarning("SIGTERM recibido - guardando estado...");
            SaveState();
        };

        var dailyPnlStart = _paperBalance;
        var dailyDate = DateTime.UtcNow.Date;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Reset diario
                if (DateTime.UtcNow.Date != dailyDate)
                {
                    dailyPnlStart = _paperBalance;
                    dailyDate = DateTime.UtcNow.Date;
                }

                // Check max daily loss
                if (_paperMode)
                {
                    var dailyLoss = (dailyPnlStart - _paperBalance) / dailyPnlStart * 100;
                    if (dailyLoss >= maxDailyLoss)
                    {
                        _logger.LogWarning("MAX DAILY LOSS alcanzado: {Loss:F2}% | Bot pausado hasta manana",
                            dailyLoss);
                        _notifications.SendAlert("Max Daily Loss",
                            $"Perdida diaria: {dailyLoss:F2}% | Bot pausado");
                        await Task.Delay(TimeSpan.FromMinutes(5), ct);
                        continue;
                    }
                }

                var openCount = _positions.Values.Count(p => p.Direction != null);

                foreach (var symbol in symbols)
                {
                    var pos = _positions[symbol];

                    var candles = await _binance.GetKlinesAsync(symbol, interval, 250);
                    if (candles.Count < 210)
                    {
                        _logger.LogWarning("[{Symbol}] Insuficientes velas ({Count}/210)", symbol, candles.Count);
                        continue;
                    }

                    var currentPrice = candles[^1].Close;

                    // Calcular ATR actual para SL dinámico
                    var quotes = candles.Select(c => c.ToQuote()).ToList();
                    var atrResults = quotes.GetAtr(14).ToList();
                    var currentAtr = (decimal?)atrResults[^1].Atr ?? 0;
                    var atrPercent = currentPrice > 0 ? currentAtr / currentPrice * 100 : 0;

                    // Decrementar cooldown
                    if (pos.CooldownRemaining > 0)
                    {
                        pos.CooldownRemaining--;
                        if (pos.Direction == null)
                        {
                            _logger.LogInformation("[{Symbol}] Cooldown: {Remaining} velas restantes",
                                symbol, pos.CooldownRemaining);
                            continue;
                        }
                    }

                    // Verificar SL/TP/Trailing si hay posicion abierta
                    if (pos.Direction != null && pos.EntryPrice > 0)
                    {
                        decimal pnl = pos.Direction == SignalType.Long
                            ? (currentPrice - pos.EntryPrice) / pos.EntryPrice * 100 * leverage
                            : (pos.EntryPrice - currentPrice) / pos.EntryPrice * 100 * leverage;

                        if (pnl > pos.PeakPnl) pos.PeakPnl = pnl;

                        // SL dinámico: usa el mayor entre SL fijo y SL basado en ATR
                        var dynamicSL = Math.Max(stopLoss, pos.DynamicSL);

                        // Stop Loss
                        if (pnl <= -dynamicSL)
                        {
                            // Capar PnL al nivel del SL (simula orden stop-loss en exchange)
                            var cappedPnl = -dynamicSL;
                            var slExitPrice = pos.Direction == SignalType.Long
                                ? pos.EntryPrice * (1 - dynamicSL / 100 / leverage)
                                : pos.EntryPrice * (1 + dynamicSL / 100 / leverage);

                            _logger.LogWarning("[{Symbol}] STOP LOSS ({SL:F1}%) | PnL real: {RealPnl:F2}% -> capado: {Capped:F2}% | SL price: {SLPrice:F2}",
                                symbol, dynamicSL, pnl, cappedPnl, slExitPrice);
                            await ClosePosition(symbol, $"Stop Loss ({dynamicSL:F1}%)", cappedPnl, slExitPrice, leverage, feePercent, cooldownCandles);
                            openCount--;
                            continue;
                        }

                        // Trailing Stop
                        if (trailingStop > 0 && pos.PeakPnl >= trailingActivation && pnl <= pos.PeakPnl - trailingStop)
                        {
                            _logger.LogInformation("[{Symbol}] TRAILING STOP | PnL: {Pnl:F2}% (peak: {Peak:F2}%)",
                                symbol, pnl, pos.PeakPnl);
                            await ClosePosition(symbol, $"Trailing (peak:{pos.PeakPnl:F1}%)", pnl, currentPrice, leverage, feePercent, cooldownCandles);
                            openCount--;
                            continue;
                        }

                        // Take Profit
                        if (pnl >= takeProfit)
                        {
                            _logger.LogInformation("[{Symbol}] TAKE PROFIT | PnL: {Pnl:F2}%", symbol, pnl);
                            await ClosePosition(symbol, "Take Profit", pnl, currentPrice, leverage, feePercent, cooldownCandles);
                            openCount--;
                            continue;
                        }

                        // Unrealized PnL en paper
                        if (_paperMode)
                        {
                            var unrealizedUsd = pos.MarginUsed * pnl / 100;
                            _logger.LogInformation("[{Symbol}] {Dir} | Entry: {Entry:F2} | Now: {Now:F2} | PnL: {Pnl:F2}% (${Usd:F2}) | SL: {SL:F1}%",
                                symbol, pos.Direction, pos.EntryPrice, currentPrice, pnl, unrealizedUsd, dynamicSL);
                        }
                        else
                        {
                            _logger.LogInformation("[{Symbol}] {Dir} | Entry: {Entry:F2} | Now: {Now:F2} | PnL: {Pnl:F2}%",
                                symbol, pos.Direction, pos.EntryPrice, currentPrice, pnl);
                        }
                    }

                    // Evaluar senal (solo si no hay cooldown activo para nuevas posiciones)
                    if (pos.Direction == null && pos.CooldownRemaining > 0)
                        continue;

                    var signal = strategy.Evaluate(candles, pos.Direction);

                    if (signal.Signal == SignalType.None)
                    {
                        if (pos.Direction == null)
                            _logger.LogInformation("[{Symbol}] Sin senal | ${Price:F2} | ATR: {ATR:F3}%",
                                symbol, currentPrice, atrPercent);
                        continue;
                    }

                    _logger.LogInformation("[{Symbol}] SENAL: {Signal} | {Reason}", symbol, signal.Signal, signal.Reason);

                    // Calcular SL dinámico basado en ATR (1.5x ATR × leverage)
                    var atrBasedSL = atrPercent * 1.5m * leverage;

                    switch (signal.Signal)
                    {
                        case SignalType.Long when pos.Direction == null && openCount < maxPositions:
                            await OpenPosition(symbol, SignalType.Long, OrderSide.Buy, currentPrice,
                                strategy.Name, signal.Reason, leverage, feePercent, atrBasedSL);
                            openCount++;
                            break;

                        case SignalType.Short when pos.Direction == null && openCount < maxPositions:
                            await OpenPosition(symbol, SignalType.Short, OrderSide.Sell, currentPrice,
                                strategy.Name, signal.Reason, leverage, feePercent, atrBasedSL);
                            openCount++;
                            break;

                        case SignalType.Long when openCount >= maxPositions:
                        case SignalType.Short when openCount >= maxPositions:
                            _logger.LogWarning("[{Symbol}] Senal ignorada: max posiciones ({Max}) alcanzado",
                                symbol, maxPositions);
                            break;

                        case SignalType.CloseLong:
                        case SignalType.CloseShort:
                            if (pos.Direction != null)
                            {
                                decimal closePnl = pos.Direction == SignalType.Long
                                    ? (currentPrice - pos.EntryPrice) / pos.EntryPrice * 100 * leverage
                                    : (pos.EntryPrice - currentPrice) / pos.EntryPrice * 100 * leverage;
                                await ClosePosition(symbol, "Signal", closePnl, currentPrice, leverage, feePercent, cooldownCandles);
                                openCount--;
                            }
                            break;
                    }

                    await Task.Delay(200);
                }

                // Resumen y guardar estado
                PrintSummary(leverage, maxPositions);
                SaveState();

                var waitMs = GetIntervalMs(intervalStr);
                await Task.Delay(waitMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error en el ciclo del bot");
                _notifications.SendAlert("Error", ex.Message);
                await Task.Delay(10000, ct);
            }
        }

        // Cerrar todas las posiciones al salir
        foreach (var pos in _positions.Values.Where(p => p.Direction != null))
        {
            _logger.LogInformation("[{Symbol}] Cerrando posicion antes de salir...", pos.Symbol);
            if (!_paperMode)
                await _binance.ClosePositionAsync(pos.Symbol);
            else
            {
                var price = await _binance.GetCurrentPriceAsync(pos.Symbol);
                decimal pnl = pos.Direction == SignalType.Long
                    ? (price - pos.EntryPrice) / pos.EntryPrice * 100 * leverage
                    : (pos.EntryPrice - price) / pos.EntryPrice * 100 * leverage;
                await ClosePosition(pos.Symbol, "Bot Stop", pnl, price, leverage, feePercent, 0);
            }
        }

        // Resumen final
        if (_paperMode)
        {
            PrintFinalReport();
            _journal?.LogSummary(_paperInitialBalance, _paperBalance, _wins, _totalTrades, _maxDrawdown, _tradeHistory);
        }

        SaveState();

        _logger.LogInformation("=== Bot detenido === | Trades: {T} | Wins: {W} | PnL: {Pnl:F2}%",
            _totalTrades, _wins, _totalPnl);
        _notifications.SendAlert("Bot Detenido",
            $"Trades: {_totalTrades} | Wins: {_wins} | PnL: {_totalPnl:F2}% | Balance: ${_paperBalance:F2}");
    }

    private async Task OpenPosition(string symbol, SignalType direction, OrderSide side,
        decimal price, string strategyName, string reason, int leverage, decimal feePercent, decimal dynamicSL)
    {
        var pos = _positions[symbol];

        if (_paperMode)
        {
            // Calcular tamanio de posicion basado en riesgo
            var marginForTrade = _paperBalance * _riskPerTrade / 100;
            var notionalValue = marginForTrade * leverage;
            var quantity = notionalValue / price;

            // Fee de entrada
            var entryFee = notionalValue * feePercent / 100;
            _paperBalance -= entryFee;

            pos.Quantity = quantity;
            pos.MarginUsed = marginForTrade;

            _logger.LogInformation("[{Symbol}] PAPER {Dir} | Precio: {Price:F2} | Qty: {Qty:F6} | Margen: ${Margin:F2} | Fee: ${Fee:F2} | SL-ATR: {SL:F1}%",
                symbol, direction, price, quantity, marginForTrade, entryFee, dynamicSL);

            _journal?.LogEntry(symbol, direction.ToString(), price, quantity,
                marginForTrade, _paperBalance, reason, _strategyName, dynamicSL);
        }
        else
        {
            await _binance.PlaceMarketOrderAsync(symbol, side);
        }

        pos.Direction = direction;
        pos.EntryPrice = price;
        pos.EntryTime = DateTime.UtcNow;
        pos.PeakPnl = 0;
        pos.DynamicSL = dynamicSL;

        _notifications.SendSignalNotification(strategyName,
            $"{(_paperMode ? "[P] " : "")}{direction} {symbol}", reason, price);
    }

    private async Task ClosePosition(string symbol, string reason, decimal pnl, decimal price,
        int leverage, decimal feePercent, int cooldownCandles)
    {
        var pos = _positions[symbol];
        var dir = pos.Direction?.ToString() ?? "?";

        if (_paperMode)
        {
            // Calcular PnL en USD
            var pnlUsd = pos.MarginUsed * pnl / 100;

            // Fee de salida
            var notionalValue = pos.Quantity * price;
            var exitFee = notionalValue * feePercent / 100;

            _paperBalance += pnlUsd - exitFee;

            // Track drawdown
            if (_paperBalance > _peakBalance)
                _peakBalance = _paperBalance;
            var currentDd = (_peakBalance - _paperBalance) / _peakBalance * 100;
            if (currentDd > _maxDrawdown)
                _maxDrawdown = currentDd;

            // Guardar trade en historial
            _tradeHistory.Add(new PaperTrade
            {
                Symbol = symbol,
                Direction = dir,
                EntryPrice = pos.EntryPrice,
                ExitPrice = price,
                EntryTime = pos.EntryTime,
                ExitTime = DateTime.UtcNow,
                Quantity = pos.Quantity,
                PnlPercent = pnl,
                PnlAbsolute = pnlUsd - exitFee,
                ExitReason = reason,
                BalanceAfter = _paperBalance
            });

            _logger.LogInformation(
                "[{Symbol}] PAPER CERRADO {Dir} | {Reason} | Entry: {Entry:F2} -> Exit: {Exit:F2} | PnL: {Pnl:F2}% (${PnlUsd:F2}) | Fee: ${Fee:F2} | Balance: ${Balance:F2}",
                symbol, dir, reason, pos.EntryPrice, price, pnl, pnlUsd, exitFee, _paperBalance);

            _journal?.LogExit(symbol, dir, pos.EntryPrice, price, pos.Quantity,
                pnl, pnlUsd - exitFee, _paperBalance, reason, _strategyName, pos.EntryTime);
        }
        else
        {
            await _binance.ClosePositionAsync(symbol);

            _logger.LogInformation(
                "[{Symbol}] CERRADO {Dir} | {Reason} | Entry: {Entry:F2} -> Exit: {Exit:F2} | PnL: {Pnl:F2}%",
                symbol, dir, reason, pos.EntryPrice, price, pnl);
        }

        _totalTrades++;
        _totalPnl += pnl;
        if (pnl > 0) _wins++;

        _notifications.SendTradeNotification(
            $"{(_paperMode ? "[P] " : "")}{reason} - {dir} {symbol}",
            $"Entry: ${pos.EntryPrice:F2} -> Exit: ${price:F2}\nPnL: {pnl:F2}%{(_paperMode ? $" | Balance: ${_paperBalance:F2}" : "")}",
            pnl > 0);

        pos.Direction = null;
        pos.EntryPrice = 0;
        pos.PeakPnl = 0;
        pos.Quantity = 0;
        pos.MarginUsed = 0;
        pos.DynamicSL = 0;
        pos.CooldownRemaining = cooldownCandles; // Activar cooldown
    }

    private async void PrintSummary(int leverage, int maxPositions)
    {
        var activePositions = _positions.Values.Where(p => p.Direction != null).ToList();

        if (_paperMode)
        {
            var totalReturn = (_paperBalance - _paperInitialBalance) / _paperInitialBalance * 100;
            var winRate = _totalTrades > 0 ? (decimal)_wins / _totalTrades * 100 : 0;

            // Calcular unrealized PnL total
            decimal unrealizedTotal = 0;
            foreach (var p in activePositions)
            {
                var price = await _binance.GetCurrentPriceAsync(p.Symbol);
                var pnl = p.Direction == SignalType.Long
                    ? (price - p.EntryPrice) / p.EntryPrice * 100 * leverage
                    : (p.EntryPrice - price) / p.EntryPrice * 100 * leverage;
                var uPnl = p.MarginUsed * pnl / 100;
                unrealizedTotal += uPnl;

                _logger.LogInformation("  [{Symbol}] {Dir} @ {Entry:F2} | Now: ${Price:F2} | PnL: {Pnl:F2}% (${Usd:F2})",
                    p.Symbol, p.Direction, p.EntryPrice, price, pnl, uPnl);
            }

            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"\n  --- PAPER TRADING RESUMEN ---");
            Console.ForegroundColor = _paperBalance >= _paperInitialBalance ? ConsoleColor.Green : ConsoleColor.Red;
            Console.WriteLine($"  Balance: ${_paperBalance:F2} ({totalReturn:+0.00;-0.00}%) | Unrealized: ${unrealizedTotal:F2}");
            Console.ResetColor();
            Console.WriteLine($"  Posiciones: {activePositions.Count}/{maxPositions} | Trades: {_wins}/{_totalTrades} ({winRate:F1}%) | DD: {_maxDrawdown:F2}%");
            Console.WriteLine();

            _logger.LogInformation(
                "--- PAPER | Balance: ${Balance:F2} ({Return:F2}%) | Unrealized: ${Unreal:F2} | Pos: {Open}/{Max} | W/T: {W}/{T} ({WR:F1}%) | DD: {DD:F2}% ---",
                _paperBalance, totalReturn, unrealizedTotal, activePositions.Count, maxPositions,
                _wins, _totalTrades, winRate, _maxDrawdown);
        }
        else
        {
            _logger.LogInformation("--- Posiciones: {Open}/{Max} | Trades: {W}/{T} | PnL total: {Pnl:F2}% ---",
                activePositions.Count, maxPositions, _wins, _totalTrades, _totalPnl);

            foreach (var p in activePositions)
            {
                var price = await _binance.GetCurrentPriceAsync(p.Symbol);
                var pnl = p.Direction == SignalType.Long
                    ? (price - p.EntryPrice) / p.EntryPrice * 100 * leverage
                    : (p.EntryPrice - price) / p.EntryPrice * 100 * leverage;
                _logger.LogInformation("  [{Symbol}] {Dir} @ {Entry:F2} | Now: {Price:F2} | PnL: {Pnl:F2}%",
                    p.Symbol, p.Direction, p.EntryPrice, price, pnl);
            }
        }
    }

    private void PrintFinalReport()
    {
        var totalReturn = (_paperBalance - _paperInitialBalance) / _paperInitialBalance * 100;
        var winRate = _totalTrades > 0 ? (decimal)_wins / _totalTrades * 100 : 0;
        var avgWin = _tradeHistory.Where(t => t.PnlAbsolute > 0).Select(t => t.PnlPercent).DefaultIfEmpty(0).Average();
        var avgLoss = _tradeHistory.Where(t => t.PnlAbsolute <= 0).Select(t => t.PnlPercent).DefaultIfEmpty(0).Average();

        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("  ╔════════════════════════════════════════════════════╗");
        Console.WriteLine("  ║          REPORTE FINAL - PAPER TRADING            ║");
        Console.WriteLine("  ╚════════════════════════════════════════════════════╝");
        Console.ResetColor();

        Console.WriteLine($"  Balance inicial:  ${_paperInitialBalance:F2}");
        Console.ForegroundColor = _paperBalance >= _paperInitialBalance ? ConsoleColor.Green : ConsoleColor.Red;
        Console.WriteLine($"  Balance final:    ${_paperBalance:F2} ({totalReturn:+0.00;-0.00}%)");
        Console.ResetColor();
        Console.WriteLine($"  Total trades:     {_totalTrades}");
        Console.WriteLine($"  Ganados:          {_wins}");
        Console.WriteLine($"  Perdidos:         {_totalTrades - _wins}");
        Console.WriteLine($"  Win rate:         {winRate:F1}%");
        Console.WriteLine($"  Max drawdown:     {_maxDrawdown:F2}%");
        Console.WriteLine($"  Avg win:          {avgWin:F2}%");
        Console.WriteLine($"  Avg loss:         {avgLoss:F2}%");

        if (_tradeHistory.Count > 0)
        {
            Console.WriteLine($"\n  --- Historial de trades ---");
            Console.WriteLine("  {0,-8} {1,-6} {2,10} {3,10} {4,8} {5,10} {6,-15}",
                "Symbol", "Dir", "Entry", "Exit", "PnL%", "PnL$", "Razon");
            Console.WriteLine("  " + new string('-', 75));

            foreach (var t in _tradeHistory)
            {
                Console.ForegroundColor = t.PnlAbsolute >= 0 ? ConsoleColor.Green : ConsoleColor.Red;
                Console.WriteLine("  {0,-8} {1,-6} {2,10:F2} {3,10:F2} {4,7:F2}% {5,9:F2}$ {6,-15}",
                    t.Symbol, t.Direction, t.EntryPrice, t.ExitPrice, t.PnlPercent, t.PnlAbsolute, t.ExitReason);
            }
            Console.ResetColor();
        }

        // Guardar reporte a archivo
        SaveTradeLog();
    }

    private void SaveTradeLog()
    {
        try
        {
            var logDir = Path.Combine(AppContext.BaseDirectory, "logs");
            Directory.CreateDirectory(logDir);
            var logFile = Path.Combine(logDir, $"paper-{DateTime.Now:yyyyMMdd-HHmmss}.log");

            using var writer = new StreamWriter(logFile);
            var totalReturn = (_paperBalance - _paperInitialBalance) / _paperInitialBalance * 100;
            var winRate = _totalTrades > 0 ? (decimal)_wins / _totalTrades * 100 : 0;

            writer.WriteLine($"PAPER TRADING REPORT - {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            writer.WriteLine($"Balance: ${_paperInitialBalance:F2} -> ${_paperBalance:F2} ({totalReturn:+0.00;-0.00}%)");
            writer.WriteLine($"Trades: {_totalTrades} | Wins: {_wins} | WR: {winRate:F1}% | MaxDD: {_maxDrawdown:F2}%");
            writer.WriteLine(new string('=', 100));

            foreach (var t in _tradeHistory)
            {
                var icon = t.PnlAbsolute >= 0 ? "WIN " : "LOSS";
                writer.WriteLine($"[{icon}] {t.EntryTime:MM/dd HH:mm} {t.Symbol,-8} {t.Direction,-6} " +
                    $"Entry: {t.EntryPrice:F2} -> Exit: {t.ExitPrice:F2} | " +
                    $"PnL: {t.PnlPercent:F2}% (${t.PnlAbsolute:F2}) | Balance: ${t.BalanceAfter:F2} | {t.ExitReason}");
            }

            _logger.LogInformation("Reporte guardado en: {File}", logFile);
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"\n  Log guardado: {logFile}");
            Console.ResetColor();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error guardando log de paper trading");
        }
    }

    private void SaveState()
    {
        try
        {
            _stateManager?.Save(new BotState
            {
                Balance = _paperBalance,
                PeakBalance = _peakBalance,
                MaxDrawdown = _maxDrawdown,
                TotalTrades = _totalTrades,
                Wins = _wins,
                TotalPnl = _totalPnl,
                StartTime = _tradeHistory.FirstOrDefault()?.EntryTime ?? DateTime.UtcNow,
                LastUpdate = DateTime.UtcNow,
                Positions = _positions.Values.Select(p => new PositionState
                {
                    Symbol = p.Symbol,
                    Direction = p.Direction?.ToString(),
                    EntryPrice = p.EntryPrice,
                    EntryTime = p.EntryTime,
                    PeakPnl = p.PeakPnl,
                    Quantity = p.Quantity,
                    MarginUsed = p.MarginUsed,
                    DynamicSL = p.DynamicSL,
                    CooldownRemaining = p.CooldownRemaining
                }).ToList(),
                TradeHistory = _tradeHistory
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error guardando estado");
        }
    }

    private static int GetIntervalMs(string interval) => interval.ToLower() switch
    {
        "1m" => 60_000,
        "3m" => 180_000,
        "5m" => 300_000,
        "15m" => 900_000,
        "30m" => 1_800_000,
        "1h" => 3_600_000,
        "4h" => 14_400_000,
        _ => 900_000
    };
}
