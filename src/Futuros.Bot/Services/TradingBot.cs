using System.Globalization;
using Futuros.Bot.Exchange;
using Futuros.Bot.Models;
using Futuros.Bot.Strategies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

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
    public decimal DynamicSL { get; set; }
    public int CooldownRemaining { get; set; }
    public DateTime LastProcessedCandleTime { get; set; }
}

public class PaperTrade
{
    public string ExecutionVersion { get; set; } = "legacy";
    public DateTime? RecordedAt { get; set; }
    public bool BothLevelsTouched { get; set; }
    public string Symbol { get; set; } = "";
    public string Direction { get; set; } = "";
    public decimal EntryPrice { get; set; }
    public decimal ExitPrice { get; set; }
    public DateTime EntryTime { get; set; }
    public DateTime ExitTime { get; set; }
    public decimal Quantity { get; set; }
    public decimal GrossPnlPercent { get; set; }
    public decimal CostsPercent { get; set; }
    public decimal FundingPercent { get; set; }
    public decimal PnlPercent { get; set; }
    public decimal PnlAbsolute { get; set; }
    public string ExitReason { get; set; } = "";
    public decimal BalanceAfter { get; set; }
}

/// <summary>
/// Forward test multi-symbol. Usa datos publicos, posiciones virtuales y la misma
/// convencion de SL/TP/trailing y costos que el backtester.
/// </summary>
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
    private decimal _paperBalance;
    private decimal _paperInitialBalance;
    private decimal _riskPerTrade;
    private decimal _slippagePercent;
    private decimal _peakBalance;
    private decimal _maxDrawdown;
    private DateTime _sessionStartedAt;
    private DateTime? _forwardTestEndsAt;
    private TradeJournal? _journal;
    private BotStateManager? _stateManager;
    private string _strategyName = "";
    private string _variantName = "BASE";
    private string _interval = "";
    private IReadOnlyList<string> _symbols = [];

    public TradingBot(
        BinanceService binance,
        NotificationService notifications,
        IConfiguration config,
        ILogger<TradingBot> logger)
    {
        _binance = binance;
        _notifications = notifications;
        _config = config;
        _logger = logger;
    }

    public Task RunLiveAsync(IStrategy strategy, CancellationToken ct) =>
        RunLiveCoreAsync(
            _ => strategy,
            strategy.Name,
            ct);

    public Task RunPortfolioAsync(
        IReadOnlyDictionary<string, IStrategy> strategiesBySymbol,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(strategiesBySymbol);
        var normalized = strategiesBySymbol.ToDictionary(
            pair => pair.Key.ToUpperInvariant(),
            pair => pair.Value,
            StringComparer.OrdinalIgnoreCase);
        var descriptor = string.Join(
            "; ",
            normalized.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}:{pair.Value.Name}"));

        return RunLiveCoreAsync(
            symbol => normalized.TryGetValue(symbol, out var strategy)
                ? strategy
                : new NoTradeStrategy("Símbolo sin estrategia asignada"),
            $"PORTFOLIO [{descriptor}]",
            ct);
    }

    private async Task RunLiveCoreAsync(
        Func<string, IStrategy> strategyResolver,
        string strategyDescriptor,
        CancellationToken ct)
    {
        var lockDirectory = Path.Combine(AppContext.BaseDirectory, "data");
        Directory.CreateDirectory(lockDirectory);
        using var stateLock = new FileStream(Path.Combine(lockDirectory, "bot_state.json.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        _symbols = _binance.GetSymbols();
        var strategiesBySymbol = _symbols.ToDictionary(
            symbol => symbol,
            strategyResolver,
            StringComparer.OrdinalIgnoreCase);
        _interval = _config["Binance:Interval"] ?? "1h";
        var interval = _binance.ParseInterval(_interval);
        var stopLoss = GetDecimal("RiskManagement:StopLossPercent", 8m);
        var takeProfit = GetDecimal("RiskManagement:TakeProfitPercent", 15m);
        var trailingStop = GetDecimal("RiskManagement:TrailingStopPercent", 4m);
        var trailingActivation = GetDecimal("RiskManagement:TrailingActivationPercent", 8m);
        var maxPositions = int.Parse(_config["RiskManagement:MaxOpenPositions"] ?? "2");
        var leverage = int.Parse(_config["Binance:Leverage"] ?? "10");
        var feePercent = GetDecimal("RiskManagement:FeePercent", 0.04m);
        var maxDailyLoss = GetDecimal("RiskManagement:MaxDailyLoss", 2m);
        var cooldownCandles = int.Parse(_config["RiskManagement:CooldownCandles"] ?? "3");
        var signalMaxAgeMinutes = int.Parse(_config["PaperTrading:SignalMaxAgeMinutes"] ?? "5");
        var marketCandleLimit = int.Parse(_config["PaperTrading:MarketCandleLimit"] ?? "700");
        var heartbeatMinutes = int.Parse(_config["Telegram:HeartbeatMinutes"] ?? "60");
        var forwardTestDays = GetDecimal("PaperTrading:ForwardTestDays", 0m);

        var requestedPaperMode = bool.Parse(_config["PaperTrading:Enabled"] ?? "true");
        if (!requestedPaperMode)
            _logger.LogWarning("PaperTrading:Enabled=false ignorado: esta version es PAPER ONLY.");

        _paperInitialBalance = GetDecimal("PaperTrading:InitialBalance", 1100m);
        _paperBalance = _paperInitialBalance;
        _riskPerTrade = GetDecimal(
            "PaperTrading:RiskPerTrade",
            GetDecimal("Backtest:RiskPerTradePercent", 1m));
        _slippagePercent = GetDecimal("Backtest:SlippagePercentPerSide", 0.03m);
        _peakBalance = _paperBalance;
        _strategyName = strategyDescriptor;
        _variantName = _config["PaperTrading:VariantName"] ?? "BASE";
        _sessionStartedAt = DateTime.UtcNow;

        ValidateRuntimeSettings(maxPositions, leverage, feePercent, maxDailyLoss, marketCandleLimit);

        var telegramTest = await _notifications.TestTelegramAsync(ct);
        if (!telegramTest.Success)
        {
            _logger.LogError("Telegram no disponible: {Reason}", telegramTest.Message);
            if (_notifications.TelegramRequired)
                throw new InvalidOperationException($"Telegram requerido: {telegramTest.Message}");
        }
        else
        {
            _logger.LogInformation("Telegram verificado: @{BotUsername}", telegramTest.BotUsername ?? "bot");
        }

        var dataDir = Path.Combine(AppContext.BaseDirectory, "data");
        _journal = new TradeJournal(dataDir, _logger);
        _stateManager = new BotStateManager(dataDir, _logger);

        var savedState = _stateManager.Load();
        if (savedState != null && !savedState.Matches(_strategyName, _interval, _symbols))
        {
            _logger.LogWarning(
                "Estado anterior ignorado: pertenece a {Strategy}/{Interval}/{Symbols}",
                savedState.StrategyName,
                savedState.Interval,
                string.Join(", ", savedState.Symbols));
            throw new InvalidOperationException("Configuración incompatible con estado existente; no se reinicia balance.");
        }

        foreach (var symbol in _symbols)
            _positions[symbol] = new SymbolPosition { Symbol = symbol };

        if (savedState != null)
            RestoreState(savedState);

        _forwardTestEndsAt = forwardTestDays > 0
            ? _sessionStartedAt.AddDays((double)forwardTestDays)
            : null;
        if (!string.IsNullOrWhiteSpace(_config["PaperUpgrade:EndTimeUtc"]))
            _forwardTestEndsAt = PaperExecution.TestEnd(_config["PaperUpgrade:EndTimeUtc"], DateTime.MaxValue);

        LogStartup(
            _strategyName,
            leverage,
            maxPositions,
            stopLoss,
            takeProfit,
            trailingStop,
            trailingActivation,
            feePercent);

        _notifications.SendAlert(
            $"Forward test PAPER {_variantName} iniciado",
            $"{_strategyName} | {string.Join(", ", _symbols)} | {_interval} | {leverage}x | " +
            $"Riesgo: {_riskPerTrade}% | Fin: {(_forwardTestEndsAt?.ToString("u") ?? "manual")}");

        AppDomain.CurrentDomain.ProcessExit += (_, _) => SaveState();

        var dailyPnlStart = _paperBalance;
        var dailyDate = DateTime.UtcNow.Date;
        var nextHeartbeat = DateTime.UtcNow.AddMinutes(Math.Max(5, heartbeatMinutes));

        while (!ct.IsCancellationRequested)
        {
            if (_forwardTestEndsAt is not null && DateTime.UtcNow >= _forwardTestEndsAt.Value)
            {
                _logger.LogInformation("Forward test completado; generando reporte final.");
                _notifications.SendAlert(
                    "Forward test completado",
                    $"Periodo: {_sessionStartedAt:u} -> {_forwardTestEndsAt.Value:u}");
                break;
            }

            try
            {
                if (DateTime.UtcNow.Date != dailyDate)
                {
                    dailyPnlStart = _paperBalance;
                    dailyDate = DateTime.UtcNow.Date;
                }

                var dailyLoss = dailyPnlStart <= 0
                    ? 0
                    : (dailyPnlStart - _paperBalance) / dailyPnlStart * 100m;
                if (dailyLoss >= maxDailyLoss)
                {
                    _logger.LogWarning(
                        "MAX DAILY LOSS alcanzado: {Loss:F2}% | Entradas pausadas hasta el siguiente dia UTC",
                        dailyLoss);
                    // Existing positions must still be managed during the pause.
                }

                var openCount = _positions.Values.Count(p => p.Direction != null);
                foreach (var symbol in _symbols)
                {
                    var symbolStopLoss = GetSymbolDecimal(symbol, "StopLossPercent", stopLoss);
                    var symbolTakeProfit = GetSymbolDecimal(symbol, "TakeProfitPercent", takeProfit);
                    var symbolTrailingStop = GetSymbolDecimal(symbol, "TrailingStopPercent", trailingStop);
                    var symbolTrailingActivation = GetSymbolDecimal(
                        symbol,
                        "TrailingActivationPercent",
                        trailingActivation);
                    openCount += await ProcessSymbolAsync(
                        symbol,
                        strategiesBySymbol[symbol],
                        interval,
                        symbolStopLoss,
                        symbolTakeProfit,
                        symbolTrailingStop,
                        symbolTrailingActivation,
                        PaperExecution.EntryAllowed(_paperBalance, _tradeHistory.Select(t => (t.ExitTime, t.PnlAbsolute)), maxDailyLoss, DateTime.UtcNow) ? maxPositions : 0,
                        openCount,
                        leverage,
                        feePercent,
                        cooldownCandles,
                        signalMaxAgeMinutes,
                        marketCandleLimit,
                        ct);
                    await Task.Delay(200, ct);
                }

                var unrealized = await PrintSummaryAsync(leverage, feePercent, maxPositions, ct);
                SaveState();

                if (DateTime.UtcNow >= nextHeartbeat)
                {
                    _notifications.SendAlert(
                        $"Paper Bot {_variantName} activo",
                        $"Balance: ${_paperBalance:F2} | No realizado: ${unrealized:F2} | " +
                        $"Posiciones: {openCount}/{maxPositions} | Trades: {_totalTrades} | Wins: {_wins} | DD: {_maxDrawdown:F2}%");
                    nextHeartbeat = DateTime.UtcNow.AddMinutes(Math.Max(5, heartbeatMinutes));
                }

                await Task.Delay(GetNextWakeDelay(), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error en el ciclo paper; reintento en 10 segundos");
                _notifications.SendAlert("Error paper", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
        }

        foreach (var pos in _positions.Values.Where(p => p.Direction != null).ToList())
        {
            var price = await _binance.GetCurrentPriceAsync(pos.Symbol);
            var pnl = CalculateLeveragedPnl(pos.Direction!.Value, pos.EntryPrice, price, leverage);
            await ClosePositionAsync(
                pos.Symbol,
                "Fin de forward test",
                pnl,
                price,
                leverage,
                feePercent,
                0,
                CancellationToken.None);
        }

        PrintFinalReport();
        _journal?.LogSummary(
            _paperInitialBalance,
            _paperBalance,
            _wins,
            _totalTrades,
            _maxDrawdown,
            _tradeHistory);
        SaveState();

        _notifications.SendAlert(
            "Paper Bot detenido",
            $"Trades: {_totalTrades} | Wins: {_wins} | PnL neto acumulado: {_totalPnl:F2}% | Balance: ${_paperBalance:F2}");
    }

    private async Task<int> ProcessSymbolAsync(
        string symbol,
        IStrategy strategy,
        Binance.Net.Enums.KlineInterval interval,
        decimal stopLoss,
        decimal takeProfit,
        decimal trailingStop,
        decimal trailingActivation,
        int maxPositions,
        int openCount,
        int leverage,
        decimal feePercent,
        int cooldownCandles,
        int signalMaxAgeMinutes,
        int marketCandleLimit,
        CancellationToken ct)
    {
        var pos = _positions[symbol];
        var marketCandles = await _binance.GetKlinesAsync(symbol, interval, marketCandleLimit);
        var intervalDuration = GetIntervalDuration(_interval);
        var now = DateTime.UtcNow;
        var candles = marketCandles
            .Where(c => c.OpenTime + intervalDuration <= now)
            .ToList();

        if (candles.Count < 210)
        {
            _logger.LogWarning("[{Symbol}] Insuficientes velas cerradas ({Count}/210)", symbol, candles.Count);
            return 0;
        }

        var completedCandle = candles[^1];
        if (completedCandle.OpenTime <= pos.LastProcessedCandleTime)
            return 0;

        var currentPrice = marketCandles[^1].Close;
        var signalAge = now - (completedCandle.OpenTime + intervalDuration);
        var signalIsFresh = signalAge <= TimeSpan.FromMinutes(signalMaxAgeMinutes);

        if (pos.CooldownRemaining > 0)
        {
            pos.CooldownRemaining--;
            if (pos.Direction == null)
            {
                _logger.LogInformation("[{Symbol}] Cooldown: {Remaining} velas", symbol, pos.CooldownRemaining);
                pos.LastProcessedCandleTime = completedCandle.OpenTime;
                return 0;
            }
        }

        if (pos.Direction != null && pos.EntryPrice > 0)
        {
            var entryBar = new DateTime(pos.EntryTime.Ticks / intervalDuration.Ticks * intervalDuration.Ticks, DateTimeKind.Utc);
            var first = pos.LastProcessedCandleTime < entryBar ? entryBar : pos.LastProcessedCandleTime + intervalDuration;
            var replay = await _binance.GetHistoricalKlinesAsync(symbol, interval, first, completedCandle.OpenTime + intervalDuration);
            var byTime = replay.Where(c => c.OpenTime >= first && c.OpenTime <= completedCandle.OpenTime).ToDictionary(c => c.OpenTime);
            for (var time = first; time <= completedCandle.OpenTime; time += intervalDuration)
                if (!byTime.ContainsKey(time)) throw new InvalidOperationException($"[{symbol}] Falta vela {time:u}; no se avanza checkpoint.");
            foreach (var bar in byTime.Values.OrderBy(c => c.OpenTime))
            {
                var fill = PaperExecution.Evaluate(bar, pos.EntryTime, pos.EntryPrice, pos.Direction.Value,
                    leverage, pos.PeakPnl, stopLoss, takeProfit, trailingStop, trailingActivation);
                if (fill.Reason is not null)
                {
                    await ClosePositionAsync(symbol, fill.Reason, fill.Gross, fill.Price!.Value,
                        leverage, feePercent, cooldownCandles, ct, bar.OpenTime + intervalDuration, fill.Ambiguous);
                    pos.LastProcessedCandleTime = bar.OpenTime;
                    SaveState();
                    return -1;
                }
                pos.PeakPnl = fill.Peak;
                pos.LastProcessedCandleTime = bar.OpenTime;
                SaveState();
            }
        }

        var signal = strategy.Evaluate(candles, pos.Direction);
        if (signal.Signal == SignalType.None)
        {
            if (pos.Direction == null)
                _logger.LogInformation("[{Symbol}] Sin senal | ${Price:F4}", symbol, currentPrice);
            pos.LastProcessedCandleTime = completedCandle.OpenTime;
            return 0;
        }

        _logger.LogInformation("[{Symbol}] SENAL: {Signal} | {Reason}", symbol, signal.Signal, signal.Reason);

        if (pos.Direction == null && signal.Signal is SignalType.Long or SignalType.Short)
        {
            if (!signalIsFresh)
            {
                _logger.LogWarning(
                    "[{Symbol}] Entrada omitida: senal con {Age:F1} minutos de antiguedad",
                    symbol,
                    signalAge.TotalMinutes);
            }
            else if (openCount >= maxPositions)
            {
                _logger.LogWarning("[{Symbol}] Entrada omitida: maximo de {Max} posiciones", symbol, maxPositions);
            }
            else if (HasCorrelatedMajorExposure(symbol, signal.Signal))
            {
                _logger.LogWarning(
                    "[{Symbol}] Entrada omitida: exposición correlacionada BTC/ETH en {Direction}",
                    symbol,
                    signal.Signal);
            }
            else
            {
                OpenPosition(
                    symbol,
                    signal.Signal,
                    await _binance.GetPaperEntryPriceAsync(symbol, signal.Signal, 0.10m, ct),
                    strategy.Name,
                    signal.Reason,
                    leverage,
                    feePercent,
                    stopLoss,
                    completedCandle.OpenTime);
                pos.LastProcessedCandleTime = completedCandle.OpenTime;
                return 1;
            }
        }
        else if (pos.Direction == SignalType.Long && signal.Signal == SignalType.CloseLong ||
                 pos.Direction == SignalType.Short && signal.Signal == SignalType.CloseShort)
        {
            var exitPrice = await _binance.GetCurrentPriceAsync(symbol);
            var pnl = CalculateLeveragedPnl(pos.Direction.Value, pos.EntryPrice, exitPrice, leverage);
            await ClosePositionAsync(symbol, "Signal", pnl, exitPrice, leverage, feePercent, cooldownCandles, ct);
            pos.LastProcessedCandleTime = completedCandle.OpenTime;
            return -1;
        }

        pos.LastProcessedCandleTime = completedCandle.OpenTime;
        return 0;
    }

    private void OpenPosition(
        string symbol,
        SignalType direction,
        decimal price,
        string strategyName,
        string reason,
        int leverage,
        decimal feePercent,
        decimal stopLoss,
        DateTime signalCandleTime)
    {
        var pos = _positions[symbol];
        var roundTripCostPercent = RoundTripCostPercent(feePercent, leverage);
        var riskBudget = _paperBalance * _riskPerTrade / 100m;
        var lossAtStopPercent = stopLoss + roundTripCostPercent;
        var marginByRisk = riskBudget / (lossAtStopPercent / 100m);
        var maxMarginPercent = GetDecimal("Backtest:MaxPositionMarginPercent", 25m);
        var marginForTrade = Math.Min(marginByRisk, _paperBalance * maxMarginPercent / 100m);
        var quantity = marginForTrade * leverage / price;

        pos.Direction = direction;
        pos.EntryPrice = price;
        pos.EntryTime = DateTime.UtcNow;
        pos.PeakPnl = 0;
        pos.Quantity = quantity;
        pos.MarginUsed = marginForTrade;
        pos.DynamicSL = stopLoss;
        pos.LastProcessedCandleTime = signalCandleTime;
        SaveState();

        _logger.LogInformation(
            "[{Symbol}] PAPER {Direction} | Precio: {Price:F4} | Qty: {Qty:F6} | Margen: ${Margin:F2} | Riesgo: {Risk}% | SL: {SL}%",
            symbol,
            direction,
            price,
            quantity,
            marginForTrade,
            _riskPerTrade,
            stopLoss);

        _journal?.LogEntry(
            symbol,
            direction.ToString(),
            price,
            quantity,
            marginForTrade,
            _paperBalance,
            reason,
            _strategyName,
            stopLoss);
        _notifications.SendSignalNotification(strategyName, $"[PAPER] {direction} {symbol}", reason, price);
    }

    private async Task ClosePositionAsync(
        string symbol,
        string reason,
        decimal grossPnlPercent,
        decimal price,
        int leverage,
        decimal feePercent,
        int cooldownCandles,
        CancellationToken ct,
        DateTime? simulatedExitTime = null,
        bool bothLevelsTouched = false)
    {
        var pos = _positions[symbol];
        if (pos.Direction is null)
            return;

        var direction = pos.Direction.Value;
        var fundingPercent = await _binance.GetFundingAdjustmentPercentAsync(
            symbol,
            pos.EntryTime,
            simulatedExitTime ?? DateTime.UtcNow,
            direction,
            leverage,
            ct, requireSuccess: true);
        var costsPercent = RoundTripCostPercent(feePercent, leverage);
        var netPnlPercent = grossPnlPercent - costsPercent + fundingPercent;
        var pnlUsd = pos.MarginUsed * netPnlPercent / 100m;
        _paperBalance = Math.Max(0, _paperBalance + pnlUsd);

        _peakBalance = Math.Max(_peakBalance, _paperBalance);
        var currentDd = _peakBalance <= 0 ? 0 : (_peakBalance - _paperBalance) / _peakBalance * 100m;
        _maxDrawdown = Math.Max(_maxDrawdown, currentDd);

        var trade = new PaperTrade
        {
            Symbol = symbol,
            Direction = direction.ToString(),
            EntryPrice = pos.EntryPrice,
            ExitPrice = price,
            EntryTime = pos.EntryTime,
            ExitTime = simulatedExitTime ?? DateTime.UtcNow,
            RecordedAt = DateTime.UtcNow,
            ExecutionVersion = PaperExecution.Version,
            BothLevelsTouched = bothLevelsTouched,
            Quantity = pos.Quantity,
            GrossPnlPercent = grossPnlPercent,
            CostsPercent = costsPercent,
            FundingPercent = fundingPercent,
            PnlPercent = netPnlPercent,
            PnlAbsolute = pnlUsd,
            ExitReason = reason,
            BalanceAfter = _paperBalance
        };
        _tradeHistory.Add(trade);

        _logger.LogInformation(
            "[{Symbol}] PAPER CERRADO {Direction} | {Reason} | Bruto: {Gross:F2}% | Costos: {Costs:F2}% | Funding: {Funding:+0.0000;-0.0000;0.0000}% | Neto: {Net:F2}% (${Usd:F2}) | Balance: ${Balance:F2}",
            symbol,
            direction,
            reason,
            grossPnlPercent,
            costsPercent,
            fundingPercent,
            netPnlPercent,
            pnlUsd,
            _paperBalance);

        _journal?.LogExit(
            symbol,
            direction.ToString(),
            pos.EntryPrice,
            price,
            pos.Quantity,
            netPnlPercent,
            pnlUsd,
            _paperBalance,
            reason,
            _strategyName,
            pos.EntryTime);

        _totalTrades++;
        _totalPnl += netPnlPercent;
        if (netPnlPercent > 0)
            _wins++;

        _notifications.SendTradeNotification(
            $"[PAPER {_variantName}] {reason} - {direction} {symbol}",
            $"Entry: ${pos.EntryPrice:F4} -> Exit: ${price:F4}\n" +
            $"Bruto: {grossPnlPercent:F2}% | Funding: {fundingPercent:+0.0000;-0.0000;0.0000}% | " +
            $"Neto: {netPnlPercent:F2}% | Balance: ${_paperBalance:F2}",
            netPnlPercent > 0);

        pos.Direction = null;
        pos.EntryPrice = 0;
        pos.EntryTime = default;
        pos.PeakPnl = 0;
        pos.Quantity = 0;
        pos.MarginUsed = 0;
        pos.DynamicSL = 0;
        pos.CooldownRemaining = cooldownCandles;
        SaveState();
    }

    private async Task<decimal> PrintSummaryAsync(
        int leverage,
        decimal feePercent,
        int maxPositions,
        CancellationToken ct)
    {
        var activePositions = _positions.Values.Where(p => p.Direction != null).ToList();
        var unrealizedTotal = 0m;
        foreach (var pos in activePositions)
        {
            ct.ThrowIfCancellationRequested();
            var price = await _binance.GetCurrentPriceAsync(pos.Symbol);
            var grossPnl = CalculateLeveragedPnl(pos.Direction!.Value, pos.EntryPrice, price, leverage);
            var netEstimate = grossPnl - RoundTripCostPercent(feePercent, leverage);
            var unrealized = pos.MarginUsed * netEstimate / 100m;
            unrealizedTotal += unrealized;
            _logger.LogInformation(
                "[{Symbol}] {Direction} @ {Entry:F4} | Now: {Price:F4} | PnL neto est.: {Pnl:F2}% (${Usd:F2})",
                pos.Symbol,
                pos.Direction,
                pos.EntryPrice,
                price,
                netEstimate,
                unrealized);
        }

        var equity = Math.Max(0, _paperBalance + unrealizedTotal);
        var audited = PaperEquityAudit.Record(_paperBalance, equity);
        _logger.LogInformation("{Version} | DD verificado desde despliegue {DD:F2}% | PnL realizado etapa {Pnl:F2} | DD anterior no revalidado", PaperExecution.Version, audited.MaxDrawdown, _paperBalance - audited.StartBalance);
        _peakBalance = Math.Max(_peakBalance, equity);
        var drawdown = _peakBalance <= 0 ? 0 : (_peakBalance - equity) / _peakBalance * 100m;
        _maxDrawdown = Math.Max(_maxDrawdown, drawdown);
        var totalReturn = (_paperBalance - _paperInitialBalance) / _paperInitialBalance * 100m;
        var winRate = _totalTrades == 0 ? 0 : (decimal)_wins / _totalTrades * 100m;

        _logger.LogInformation(
            "--- PAPER | Balance: ${Balance:F2} ({Return:+0.00;-0.00;0.00}%) | No realizado: ${Unrealized:F2} | Pos: {Open}/{Max} | W/T: {Wins}/{Trades} ({WinRate:F1}%) | DD: {DD:F2}% ---",
            _paperBalance,
            totalReturn,
            unrealizedTotal,
            activePositions.Count,
            maxPositions,
            _wins,
            _totalTrades,
            winRate,
            _maxDrawdown);

        return unrealizedTotal;
    }

    private void RestoreState(BotState state)
    {
        _paperBalance = state.Balance;
        _peakBalance = state.PeakBalance;
        _maxDrawdown = state.MaxDrawdown;
        _totalTrades = state.TotalTrades;
        _wins = state.Wins;
        _totalPnl = state.TotalPnl;
        _sessionStartedAt = state.StartTime == default ? DateTime.UtcNow : state.StartTime;
        _tradeHistory.AddRange(state.TradeHistory);
        var expected = _paperInitialBalance;
        foreach (var trade in _tradeHistory)
        {
            expected = Math.Max(0, expected + trade.PnlAbsolute);
            if (Math.Abs(expected - trade.BalanceAfter) > 0.00000001m)
                throw new InvalidOperationException("Ledger V2 inconsistente; no se inicia.");
        }
        if (Math.Abs(expected - _paperBalance) > 0.00000001m || state.TotalTrades != _tradeHistory.Count)
            throw new InvalidOperationException("Balance V2 no coincide con historial.");

        foreach (var saved in state.Positions)
        {
            if (!_positions.TryGetValue(saved.Symbol, out var pos))
                continue;

            pos.Direction = string.IsNullOrWhiteSpace(saved.Direction)
                ? null
                : Enum.Parse<SignalType>(saved.Direction);
            pos.EntryPrice = saved.EntryPrice;
            pos.EntryTime = saved.EntryTime;
            pos.PeakPnl = saved.PeakPnl;
            pos.Quantity = saved.Quantity;
            pos.MarginUsed = saved.MarginUsed;
            pos.DynamicSL = saved.DynamicSL;
            pos.CooldownRemaining = saved.CooldownRemaining;
            pos.LastProcessedCandleTime = saved.LastProcessedCandleTime;
        }

        _logger.LogInformation(
            "Estado restaurado | Balance: ${Balance:F2} | Trades: {Wins}/{Trades} | DD: {DD:F2}% | Inicio: {Start:u}",
            _paperBalance,
            _wins,
            _totalTrades,
            _maxDrawdown,
            _sessionStartedAt);
    }

    private void SaveState()
    {
        try
        {
            _stateManager?.Save(new BotState
            {
                StrategyName = _strategyName,
                Interval = _interval,
                Symbols = _symbols.ToList(),
                Balance = _paperBalance,
                PeakBalance = _peakBalance,
                MaxDrawdown = _maxDrawdown,
                TotalTrades = _totalTrades,
                Wins = _wins,
                TotalPnl = _totalPnl,
                StartTime = _sessionStartedAt,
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
                    CooldownRemaining = p.CooldownRemaining,
                    LastProcessedCandleTime = p.LastProcessedCandleTime
                }).ToList(),
                TradeHistory = _tradeHistory
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error guardando estado paper");
            throw;
        }
    }

    private void LogStartup(
        string strategyName,
        int leverage,
        int maxPositions,
        decimal stopLoss,
        decimal takeProfit,
        decimal trailingStop,
        decimal trailingActivation,
        decimal feePercent)
    {
        _logger.LogInformation("=== FORWARD TEST PAPER ONLY ===");
        _logger.LogInformation("Estrategia: {Strategy}", strategyName);
        _logger.LogInformation("Symbols: {Symbols}", string.Join(", ", _symbols));
        _logger.LogInformation(
            "Intervalo: {Interval} | Leverage: {Leverage}x | Max posiciones: {Max}",
            _interval,
            leverage,
            maxPositions);
        _logger.LogInformation(
            "SL: {SL}% | TP: {TP}% | Trailing: {Trail}% (activa: {Activation}%)",
            stopLoss,
            takeProfit,
            trailingStop,
            trailingActivation);
        _logger.LogInformation(
            "Balance: ${Balance:F2} | Riesgo/trade: {Risk}% | Fee: {Fee}% | Slippage: {Slippage}%/lado",
            _paperBalance,
            _riskPerTrade,
            feePercent,
            _slippagePercent);
        foreach (var symbol in _symbols)
        {
            var symbolStop = GetSymbolDecimal(symbol, "StopLossPercent", stopLoss);
            var symbolTake = GetSymbolDecimal(symbol, "TakeProfitPercent", takeProfit);
            var symbolTrail = GetSymbolDecimal(symbol, "TrailingStopPercent", trailingStop);
            var symbolActivation = GetSymbolDecimal(
                symbol,
                "TrailingActivationPercent",
                trailingActivation);
            if (symbolStop != stopLoss || symbolTake != takeProfit ||
                symbolTrail != trailingStop || symbolActivation != trailingActivation)
            {
                _logger.LogInformation(
                    "[{Symbol}] Perfil propio SL {SL}% | TP {TP}% | trailing {Trail}% (activa {Activation}%)",
                    symbol,
                    symbolStop,
                    symbolTake,
                    symbolTrail,
                    symbolActivation);
            }
        }
        if (_forwardTestEndsAt is not null)
            _logger.LogInformation("Periodo: {Start:u} -> {End:u}", _sessionStartedAt, _forwardTestEndsAt.Value);

        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("\n*** FORWARD TEST PAPER ONLY - CERO ORDENES REALES ***");
        Console.WriteLine($"Balance virtual: ${_paperBalance:F2} | Riesgo: {_riskPerTrade}%");
        Console.WriteLine($"Estrategia: {strategyName} | {_interval} | {string.Join(", ", _symbols)}");
        if (_forwardTestEndsAt is not null)
            Console.WriteLine($"Fin automatico: {_forwardTestEndsAt.Value:u}");
        Console.ResetColor();
    }

    private void PrintFinalReport()
    {
        var totalReturn = (_paperBalance - _paperInitialBalance) / _paperInitialBalance * 100m;
        var winRate = _totalTrades == 0 ? 0 : (decimal)_wins / _totalTrades * 100m;
        var grossProfit = _tradeHistory.Where(t => t.PnlAbsolute > 0).Sum(t => t.PnlAbsolute);
        var grossLoss = -_tradeHistory.Where(t => t.PnlAbsolute < 0).Sum(t => t.PnlAbsolute);
        var profitFactor = grossLoss == 0 ? (grossProfit > 0 ? 99m : 0m) : grossProfit / grossLoss;

        _logger.LogInformation("=== REPORTE FINAL PAPER ===");
        _logger.LogInformation(
            "Balance: ${Initial:F2} -> ${Final:F2} ({Return:+0.00;-0.00;0.00}%) | Trades: {Trades} | WR: {WinRate:F1}% | PF: {PF:F2} | DD: {DD:F2}%",
            _paperInitialBalance,
            _paperBalance,
            totalReturn,
            _totalTrades,
            winRate,
            profitFactor,
            _maxDrawdown);

        SaveTradeLog(totalReturn, winRate, profitFactor);
    }

    private void SaveTradeLog(decimal totalReturn, decimal winRate, decimal profitFactor)
    {
        try
        {
            var logDir = Path.Combine(AppContext.BaseDirectory, "logs");
            Directory.CreateDirectory(logDir);
            var path = Path.Combine(logDir, $"paper-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            using var writer = new StreamWriter(path);
            writer.WriteLine($"FORWARD TEST PAPER - {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            writer.WriteLine($"Estrategia: {_strategyName} | Intervalo: {_interval} | Symbols: {string.Join(", ", _symbols)}");
            writer.WriteLine($"Periodo: {_sessionStartedAt:u} -> {DateTime.UtcNow:u}");
            writer.WriteLine($"Balance: ${_paperInitialBalance:F2} -> ${_paperBalance:F2} ({totalReturn:+0.00;-0.00;0.00}%)");
            writer.WriteLine($"Trades: {_totalTrades} | Wins: {_wins} | WR: {winRate:F1}% | PF: {profitFactor:F2} | DD: {_maxDrawdown:F2}%");
            writer.WriteLine(new string('=', 110));

            foreach (var trade in _tradeHistory)
            {
                writer.WriteLine(
                    $"{trade.EntryTime:u} {trade.Symbol,-8} {trade.Direction,-5} " +
                    $"{trade.EntryPrice:F4}->{trade.ExitPrice:F4} | Bruto {trade.GrossPnlPercent:F2}% | " +
                    $"Costos {trade.CostsPercent:F2}% | Funding {trade.FundingPercent:+0.0000;-0.0000;0.0000}% | " +
                    $"Neto {trade.PnlPercent:F2}% (${trade.PnlAbsolute:F2}) | {trade.ExitReason}");
            }

            _logger.LogInformation("Reporte paper guardado: {Path}", path);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error guardando reporte paper");
        }
    }

    private void ValidateRuntimeSettings(
        int maxPositions,
        int leverage,
        decimal feePercent,
        decimal maxDailyLoss,
        int marketCandleLimit)
    {
        if (!BinanceService.PaperOnly || _binance.CanPlaceOrders)
            throw new InvalidOperationException("La barrera PAPER ONLY no esta activa.");
        if (_symbols.Count == 0)
            throw new InvalidOperationException("No hay simbolos configurados.");
        if (_riskPerTrade is <= 0 or > 2)
            throw new InvalidOperationException("PaperTrading:RiskPerTrade debe estar entre 0 y 2%.");
        if (maxPositions is < 1 or > 5)
            throw new InvalidOperationException("RiskManagement:MaxOpenPositions debe estar entre 1 y 5 para este forward test paper.");
        if (leverage is < 1 or > 20)
            throw new InvalidOperationException("Binance:Leverage debe estar entre 1 y 20 en paper.");
        if (feePercent < 0 || _slippagePercent < 0 || maxDailyLoss <= 0)
            throw new InvalidOperationException("Fee, slippage y limite diario deben ser validos.");
        if (marketCandleLimit is < 210 or > 1500)
            throw new InvalidOperationException("PaperTrading:MarketCandleLimit debe estar entre 210 y 1500.");
    }

    private bool HasCorrelatedMajorExposure(string symbol, SignalType direction)
    {
        if (!bool.TryParse(_config["PaperTrading:LimitCorrelatedMajors"], out var enabled) || !enabled)
            return false;
        if (symbol is not ("BTCUSDT" or "ETHUSDT"))
            return false;

        var correlated = symbol == "BTCUSDT" ? "ETHUSDT" : "BTCUSDT";
        return _positions.TryGetValue(correlated, out var other) && other.Direction == direction;
    }

    private decimal RoundTripCostPercent(decimal feePercent, int leverage) =>
        (feePercent + _slippagePercent) * 2m * leverage;

    private decimal GetDecimal(string key, decimal fallback)
    {
        var raw = _config[key];
        return decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ||
               decimal.TryParse(raw, NumberStyles.Number, CultureInfo.CurrentCulture, out value)
            ? value
            : fallback;
    }

    private decimal GetSymbolDecimal(string symbol, string setting, decimal fallback)
    {
        var value = GetDecimal($"RiskManagement:SymbolOverrides:{symbol}:{setting}", fallback);
        if (value <= 0)
            throw new InvalidOperationException(
                $"RiskManagement:SymbolOverrides:{symbol}:{setting} debe ser mayor que cero.");
        return value;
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

    private static TimeSpan GetIntervalDuration(string interval) => interval.ToLowerInvariant() switch
    {
        "1m" => TimeSpan.FromMinutes(1),
        "3m" => TimeSpan.FromMinutes(3),
        "5m" => TimeSpan.FromMinutes(5),
        "15m" => TimeSpan.FromMinutes(15),
        "30m" => TimeSpan.FromMinutes(30),
        "1h" => TimeSpan.FromHours(1),
        "4h" => TimeSpan.FromHours(4),
        "1d" => TimeSpan.FromDays(1),
        _ => TimeSpan.FromHours(1)
    };

    private static TimeSpan GetDelayUntilNextCandle(string interval)
    {
        var duration = GetIntervalDuration(interval);
        var now = DateTime.UtcNow;
        var elapsedTicks = now.Ticks - DateTime.UnixEpoch.Ticks;
        var nextTicks = ((elapsedTicks / duration.Ticks) + 1) * duration.Ticks;
        var next = DateTime.UnixEpoch.AddTicks(nextTicks).AddSeconds(5);
        return next > now ? next - now : TimeSpan.FromSeconds(5);
    }

    private TimeSpan GetNextWakeDelay()
    {
        var untilCandle = GetDelayUntilNextCandle(_interval);
        if (_forwardTestEndsAt is null)
            return untilCandle;

        var untilEnd = _forwardTestEndsAt.Value - DateTime.UtcNow;
        if (untilEnd <= TimeSpan.Zero)
            return TimeSpan.FromMilliseconds(1);
        return untilEnd < untilCandle ? untilEnd : untilCandle;
    }
}
