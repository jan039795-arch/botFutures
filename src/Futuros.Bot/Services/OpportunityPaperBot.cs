using System.Globalization;
using System.Text.Json;
using Binance.Net.Enums;
using Futuros.Bot.Exchange;
using Futuros.Bot.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Services;

public sealed record OpportunityPaperPosition
{
    public string Symbol { get; init; } = "";
    public SignalType Direction { get; init; }
    public decimal EntryPrice { get; init; }
    public DateTime EntryTime { get; init; }
    public decimal Quantity { get; init; }
    public decimal MarginUsed { get; init; }
    public decimal PeakPnlPercent { get; set; }
    public DateTime LastProcessedCandleTime { get; set; }
    public decimal EntryScore { get; init; }
    public string EntryReason { get; init; } = "";
}

public sealed record OpportunityPaperTrade
{
    public string ExecutionVersion { get; init; } = "legacy";
    public decimal EntryScore { get; init; }
    public string EntryReason { get; init; } = "";
    public string Symbol { get; init; } = "";
    public SignalType Direction { get; init; }
    public DateTime EntryTime { get; init; }
    public DateTime ExitTime { get; init; }
    public decimal EntryPrice { get; init; }
    public decimal ExitPrice { get; init; }
    public decimal GrossPnlPercent { get; init; }
    public decimal FundingPercent { get; init; }
    public decimal CostPercent { get; init; }
    public decimal NetPnlPercent { get; init; }
    public decimal PnlAbsolute { get; init; }
    public decimal BalanceAfter { get; init; }
    public string ExitReason { get; init; } = "";
    public DateTime? ExitCandleOpenTime { get; init; }
    public DateTime? RecordedAt { get; init; }
    public bool BothLevelsTouched { get; init; }
}

public sealed record OpportunityPaperState
{
    public string Version { get; init; } = "OPPORTUNITY-PAPER-V1";
    public DateTime StartTime { get; init; }
    public DateTime LastUpdate { get; init; }
    public decimal InitialBalance { get; init; }
    public decimal Balance { get; init; }
    public decimal PeakEquity { get; init; }
    public decimal MaxDrawdownPercent { get; init; }
    public List<OpportunityPaperPosition> Positions { get; init; } = [];
    public List<OpportunityPaperTrade> Trades { get; init; } = [];
}

/// <summary>
/// Tercera cartera PAPER. Convierte exclusivamente clasificaciones OPORTUNIDAD
/// del escáner dinámico en posiciones virtuales. No contiene ni invoca métodos
/// para colocar órdenes reales.
/// </summary>
public sealed class OpportunityPaperBot
{
    private const string StateVersion = "OPPORTUNITY-PAPER-V1";
    private readonly BinanceService _binance;
    private readonly OpportunityScannerService _scanner;
    private readonly NotificationService _notifications;
    private readonly IConfiguration _config;
    private readonly ILogger<OpportunityPaperBot> _logger;
    private readonly Dictionary<string, OpportunityPaperPosition> _positions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<OpportunityPaperTrade> _trades = [];

    private decimal _initialBalance;
    private decimal _balance;
    private decimal _peakEquity;
    private decimal _maxDrawdownPercent;
    private decimal _riskPerTrade;
    private decimal _stopLossPercent;
    private decimal _takeProfitPercent;
    private decimal _trailingStopPercent;
    private decimal _trailingActivationPercent;
    private decimal _feePercent;
    private decimal _slippagePercent;
    private decimal _momentumReversalPercent;
    private decimal _profitLockActivationPercent;
    private decimal _profitLockRetraceFraction;
    private decimal _profitLockBreakevenFloorPercent;
    private int _leverage;
    private int _maxPositions;
    private int _maximumHoldingHours;
    private int _cooldownHours;
    private DateTime _startTime;
    private DateTime _endTime;

    public OpportunityPaperBot(
        BinanceService binance,
        OpportunityScannerService scanner,
        NotificationService notifications,
        IConfiguration config,
        ILogger<OpportunityPaperBot> logger)
    {
        _binance = binance;
        _scanner = scanner;
        _notifications = notifications;
        _config = config;
        _logger = logger;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var stateLock = AcquireStateLock();
        LoadSettings();
        ValidatePaperOnly();

        var telegram = await _notifications.TestTelegramAsync(cancellationToken);
        if (!telegram.Success && _notifications.TelegramRequired)
            throw new InvalidOperationException($"Telegram requerido: {telegram.Message}");

        RestoreState();
        _endTime = _startTime.AddDays((double)GetDecimal("OpportunityPaper:ForwardTestDays", 7m));
        _endTime = PaperExecution.TestEnd(_config["PaperUpgrade:EndTimeUtc"], _endTime);
        LogStartup(telegram);
        _notifications.SendAlert(
            "Tercera instancia PAPER iniciada",
            $"Oportunidades dinámicas | ${_balance:F2} virtuales | Riesgo {_riskPerTrade}% | " +
            $"Máx {_maxPositions} posiciones | Fin {_endTime:u}");

        // Reconcile even if the test expired while offline, before a market close.
        await ManageOpenPositionsAsync(cancellationToken);
        SaveState();

        while (!cancellationToken.IsCancellationRequested && DateTime.UtcNow < _endTime)
        {
            try
            {
                await ManageOpenPositionsAsync(cancellationToken);
                SaveState(); // No new entries while persistence is unavailable.
                var report = await _scanner.ScanAsync(notifyTelegram: false, cancellationToken);
                await OpenNewOpportunitiesAsync(report, cancellationToken);
                await UpdateEquityAsync(cancellationToken);
                SaveState();
                PrintSummary(report);
                await Task.Delay(NextWakeDelay(), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error en cartera dinámica PAPER; reintento en un minuto");
                _notifications.SendAlert("Error PAPER dinámico", ex.Message);
                await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
            }
        }

        await CloseAllAtMarketAsync("Fin de forward test", CancellationToken.None);
        await UpdateEquityAsync(CancellationToken.None);
        SaveState();
        PrintFinalSummary();
    }

    public async Task ReconcileAsync(bool apply, CancellationToken cancellationToken)
    {
        if (!File.Exists(StatePath()))
            throw new InvalidOperationException("No hay estado PAPER existente para reconciliar; no se crea ni reinicia una cartera.");
        using var stateLock = apply ? AcquireStateLock() : null;
        LoadSettings();
        ValidatePaperOnly();
        RestoreState();
        _endTime = _startTime.AddDays((double)GetDecimal("OpportunityPaper:ForwardTestDays", 7m));
        _endTime = PaperExecution.TestEnd(_config["PaperUpgrade:EndTimeUtc"], _endTime);
        await ManageOpenPositionsAsync(cancellationToken, dryRun: !apply);
        if (apply)
        {
            await UpdateEquityAsync(cancellationToken);
            SaveState();
        }
        _logger.LogInformation("Reconciliación PAPER {Mode} | Balance {Balance:F8} | Pos {Positions} | Trades {Trades}",
            apply ? "APLICADA (sin nuevas entradas)" : "VISTA PREVIA (sin modificar estado)",
            _balance, _positions.Count, _trades.Count);
    }

    private async Task ManageOpenPositionsAsync(CancellationToken cancellationToken, bool dryRun = false)
    {
        var now = DateTime.UtcNow;
        var asOf = now < _endTime ? now : _endTime;
        var rules = new OpportunityExitRules(_leverage, _stopLossPercent, _takeProfitPercent,
            _trailingStopPercent, _trailingActivationPercent, _maximumHoldingHours, _momentumReversalPercent,
            _profitLockActivationPercent, _profitLockRetraceFraction, _profitLockBreakevenFloorPercent);
        var pending = new List<(OpportunityPaperPosition Position, OpportunityCandleStep Step, decimal? Funding)>();
        foreach (var position in _positions.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = OpportunityCandleRecovery.FirstPending(position);
            if (first >= OpportunityCandleRecovery.Hour(asOf)) continue;
            var market = await _binance.GetHistoricalKlinesAsync(
                position.Symbol, KlineInterval.OneHour, first.AddHours(-4), asOf);
            var steps = OpportunityCandleRecovery.Plan(position, market, asOf, rules);
            _logger.LogInformation("[{Symbol}] Recuperación PAPER: {Count} vela(s) desde {First:u}; convención OHLC: SL primero, hora de cierre de vela",
                position.Symbol, steps.Count, first);
            foreach (var step in steps)
            {
                decimal? funding = null;
                if (step.ExitReason is not null)
                {
                    // Fetch all funding successfully before advancing any checkpoint.
                    funding = await _binance.GetFundingAdjustmentPercentAsync(position.Symbol,
                        position.EntryTime, step.ExitTime, position.Direction, _leverage,
                        cancellationToken, requireSuccess: true);
                    _logger.LogInformation("[{Symbol}] Cierre PAPER previsto: {Reason} @ {Price} | Vela {Candle:u} | Hora simulada {Exit:u} | Ambos niveles {Both} | Funding {Funding}% | PnL {Pnl:F8}",
                        position.Symbol, step.ExitReason, step.ExitPrice, step.OpenTime, step.ExitTime,
                        step.BothLevelsTouched, funding,
                        position.MarginUsed * (step.GrossPnlPercent - RoundTripCostPercent() + funding.Value) / 100m);
                }
                pending.Add((position, step, funding));
            }
        }
        if (dryRun) return;

        foreach (var (position, step, funding) in pending.OrderBy(item => item.Step.OpenTime)
                     .ThenBy(item => item.Position.Symbol, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (step.ExitReason is not null)
            {
                await ClosePositionAsync(position, step.ExitPrice!.Value, step.GrossPnlPercent,
                    step.ExitReason, cancellationToken, step.ExitTime, step, funding);
            }
            else
            {
                position.PeakPnlPercent = step.PeakPnlPercent;
                position.LastProcessedCandleTime = step.OpenTime;
                SaveState();
            }
        }
    }

    private async Task OpenNewOpportunitiesAsync(OpportunityScanReport report, CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow - report.GeneratedAtUtc > TimeSpan.FromMinutes(5) ||
            !PaperExecution.EntryAllowed(_balance, _trades.Select(t => (t.ExitTime, t.PnlAbsolute)),
                GetDecimal("OpportunityPaper:MaxDailyLossPercent", 2m), DateTime.UtcNow))
        { _logger.LogWarning("Entradas omitidas: informe obsoleto o límite diario."); return; }
        foreach (var candidate in report.Candidates
                     .Where(item => item.Classification.StartsWith("OPORTUNIDAD", StringComparison.Ordinal))
                     .OrderByDescending(item => item.Score))
        {
            if (_positions.Count >= _maxPositions)
                break;
            if (_positions.ContainsKey(candidate.Symbol) || IsCoolingDown(candidate.Symbol))
                continue;

            var direction = candidate.Direction == "LONG" ? SignalType.Long : SignalType.Short;
            if (GetInt("OpportunityPaper:RequireAligned12hTrend", 1) == 1 &&
                (direction == SignalType.Long ? candidate.Return12hPercent <= 0 : candidate.Return12hPercent >= 0))
            { _logger.LogInformation("[{Symbol}] Entrada omitida: tendencia 12h no alineada", candidate.Symbol); continue; }
            if (_positions.Values.Count(p => p.Direction == direction) >= GetInt("OpportunityPaper:MaxSameDirectionPositions", 3))
            { _logger.LogInformation("[{Symbol}] Entrada omitida: límite exposición en {Direction}", candidate.Symbol, direction); continue; }
            if (candidate.LastPrice <= 0)
                continue;

            var roundTripCost = RoundTripCostPercent();
            var riskDollars = _balance * _riskPerTrade / 100m;
            var margin = riskDollars / ((_stopLossPercent + roundTripCost) / 100m);
            margin = Math.Min(margin, _balance * 0.20m);
            margin = Math.Min(margin, Math.Max(0, _balance * 0.80m - _positions.Values.Sum(p => p.MarginUsed)));
            if (margin <= 0)
                continue;

            decimal entryPrice;
            try { entryPrice = await _binance.GetPaperEntryPriceAsync(candidate.Symbol, direction,
                GetDecimal("OpportunityPaper:MaximumSpreadPercent", 0.10m), cancellationToken); }
            catch (InvalidOperationException ex) { _logger.LogWarning("{Reason}", ex.Message); continue; }
            if (Math.Abs(entryPrice / candidate.LastPrice - 1m) * 100m > 0.5m)
            { _logger.LogInformation("[{Symbol}] Entrada omitida: precio se alejó del escaneo", candidate.Symbol); continue; }

            var position = new OpportunityPaperPosition
            {
                Symbol = candidate.Symbol,
                Direction = direction,
                EntryPrice = entryPrice,
                EntryTime = DateTime.UtcNow,
                Quantity = margin * _leverage / entryPrice,
                MarginUsed = margin,
                PeakPnlPercent = 0,
                LastProcessedCandleTime = DateTime.MinValue,
                EntryScore = candidate.Score,
                EntryReason = candidate.Reason
            };
            _positions[candidate.Symbol] = position;
            SaveState();
            _logger.LogInformation(
                "[{Symbol}] PAPER DINÁMICO ABIERTO {Direction} @ {Price} | Margen ${Margin:F2} | Score {Score:F1} | {Reason}",
                candidate.Symbol,
                direction,
                entryPrice,
                margin,
                candidate.Score,
                candidate.Reason);
            _notifications.SendTradeNotification(
                $"[PAPER DINÁMICO] ABIERTO {direction} {candidate.Symbol}",
                $"Entrada: {entryPrice} | Margen: ${margin:F2} | Score: {candidate.Score:F1}\n" +
                $"{candidate.Reason}",
                isProfit: true);
        }
    }

    private async Task ClosePositionAsync(
        OpportunityPaperPosition position,
        decimal exitPrice,
        decimal grossPnlPercent,
        string reason,
        CancellationToken cancellationToken,
        DateTime? exitTime = null,
        OpportunityCandleStep? candleStep = null,
        decimal? knownFunding = null)
    {
        var effectiveExitTime = exitTime ?? DateTime.UtcNow;
        var fundingPercent = knownFunding ?? await _binance.GetFundingAdjustmentPercentAsync(
            position.Symbol,
            position.EntryTime,
            effectiveExitTime,
            position.Direction,
            _leverage,
            cancellationToken, requireSuccess: true);
        var costPercent = RoundTripCostPercent();
        var netPnlPercent = grossPnlPercent - costPercent + fundingPercent;
        var pnlAbsolute = position.MarginUsed * netPnlPercent / 100m;
        _balance = Math.Max(0, _balance + pnlAbsolute);
        var trade = new OpportunityPaperTrade
        {
            ExecutionVersion = PaperExecution.Version, EntryScore = position.EntryScore, EntryReason = position.EntryReason,
            Symbol = position.Symbol,
            Direction = position.Direction,
            EntryTime = position.EntryTime,
            ExitTime = effectiveExitTime,
            EntryPrice = position.EntryPrice,
            ExitPrice = exitPrice,
            GrossPnlPercent = grossPnlPercent,
            FundingPercent = fundingPercent,
            CostPercent = costPercent,
            NetPnlPercent = netPnlPercent,
            PnlAbsolute = pnlAbsolute,
            BalanceAfter = _balance,
            ExitReason = reason,
            ExitCandleOpenTime = candleStep?.OpenTime,
            RecordedAt = DateTime.UtcNow,
            BothLevelsTouched = candleStep?.BothLevelsTouched ?? false
        };
        _trades.Add(trade);
        _positions.Remove(position.Symbol);
        SaveState();
        _logger.LogInformation(
            "[{Symbol}] PAPER DINÁMICO CERRADO {Direction} | {Reason} | Neto {Net:F2}% (${Usd:F2}) | Balance ${Balance:F2}",
            position.Symbol,
            position.Direction,
            reason,
            netPnlPercent,
            pnlAbsolute,
            _balance);
        _notifications.SendTradeNotification(
            $"[PAPER DINÁMICO] CERRADO {position.Direction} {position.Symbol}",
            $"{reason} | Bruto {grossPnlPercent:F2}% | Neto {netPnlPercent:F2}% | " +
            $"PnL ${pnlAbsolute:F2} | Balance ${_balance:F2}",
            pnlAbsolute > 0);
    }

    private async Task CloseAllAtMarketAsync(string reason, CancellationToken cancellationToken)
    {
        foreach (var position in _positions.Values.ToList())
        {
            var price = await _binance.GetCurrentPriceAsync(position.Symbol);
            PaperExecution.ValidPrice(price);
            await ClosePositionAsync(
                position,
                price,
                LeveragedPnl(position.Direction, position.EntryPrice, price),
                reason,
                cancellationToken);
        }
    }

    private async Task UpdateEquityAsync(CancellationToken cancellationToken)
    {
        decimal unrealized = 0;
        foreach (var position in _positions.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var price = await _binance.GetCurrentPriceAsync(position.Symbol);
            PaperExecution.ValidPrice(price);
            var netPnl = LeveragedPnl(position.Direction, position.EntryPrice, price) - RoundTripCostPercent();
            unrealized += position.MarginUsed * netPnl / 100m;
        }

        var equity = Math.Max(0, _balance + unrealized);
        var audited = PaperEquityAudit.Record(_balance, equity);
        _logger.LogInformation("{Version} | DD etapa {DD:F2}% | PnL etapa {Pnl:F2}", PaperExecution.Version, audited.MaxDrawdown, _balance - audited.StartBalance);
        _peakEquity = Math.Max(_peakEquity, equity);
        var drawdown = _peakEquity <= 0 ? 0 : (_peakEquity - equity) / _peakEquity * 100m;
        _maxDrawdownPercent = Math.Max(_maxDrawdownPercent, drawdown);
    }

    private void PrintSummary(OpportunityScanReport report)
    {
        var wins = _trades.Count(trade => trade.PnlAbsolute > 0);
        var winRate = _trades.Count == 0 ? 0 : (decimal)wins / _trades.Count * 100m;
        var totalReturn = (_balance / _initialBalance - 1m) * 100m;
        var actionable = report.Candidates.Count(candidate =>
            candidate.Classification.StartsWith("OPORTUNIDAD", StringComparison.Ordinal));
        _logger.LogInformation(
            "--- PAPER DINÁMICO | Balance ${Balance:F2} ({Return:+0.00;-0.00;0.00}%) | Pos {Open}/{Max} | W/T {Wins}/{Trades} ({WR:F1}%) | DD {DD:F2}% | Señales {Signals} ---",
            _balance,
            totalReturn,
            _positions.Count,
            _maxPositions,
            wins,
            _trades.Count,
            winRate,
            _maxDrawdownPercent,
            actionable);
    }

    private void PrintFinalSummary()
    {
        var wins = _trades.Count(trade => trade.PnlAbsolute > 0);
        var winRate = _trades.Count == 0 ? 0 : (decimal)wins / _trades.Count * 100m;
        var totalReturn = (_balance / _initialBalance - 1m) * 100m;
        _logger.LogInformation(
            "=== FINAL PAPER DINÁMICO | ${Initial:F2} -> ${Balance:F2} ({Return:+0.00;-0.00;0.00}%) | Trades {Trades} | WR {WR:F1}% | DD {DD:F2}% ===",
            _initialBalance,
            _balance,
            totalReturn,
            _trades.Count,
            winRate,
            _maxDrawdownPercent);
        _notifications.SendAlert(
            "Tercera instancia PAPER finalizada",
            $"${_initialBalance:F2} -> ${_balance:F2} ({totalReturn:+0.00;-0.00;0.00}%) | " +
            $"Trades {_trades.Count} | WR {winRate:F1}% | DD {_maxDrawdownPercent:F2}%");
    }

    private void LoadSettings()
    {
        _initialBalance = GetDecimal("OpportunityPaper:InitialBalance", 3500m);
        _balance = _initialBalance;
        _peakEquity = _initialBalance;
        _riskPerTrade = GetDecimal("OpportunityPaper:RiskPerTradePercent", 0.5m);
        _stopLossPercent = GetDecimal("OpportunityPaper:StopLossPercent", 8m);
        _takeProfitPercent = GetDecimal("OpportunityPaper:TakeProfitPercent", 15m);
        _trailingStopPercent = GetDecimal("OpportunityPaper:TrailingStopPercent", 3m);
        _trailingActivationPercent = GetDecimal("OpportunityPaper:TrailingActivationPercent", 6m);
        _feePercent = GetDecimal("RiskManagement:FeePercent", 0.04m);
        _slippagePercent = GetDecimal("Backtest:SlippagePercentPerSide", 0.03m);
        _momentumReversalPercent = GetDecimal("OpportunityPaper:MomentumReversal4hPercent", 4m);
        _profitLockActivationPercent = GetDecimal("OpportunityPaper:ProfitLockActivationPercent", 12m);
        _profitLockRetraceFraction = GetDecimal("OpportunityPaper:ProfitLockRetraceFraction", 0.35m);
        _profitLockBreakevenFloorPercent = GetDecimal("OpportunityPaper:ProfitLockBreakevenFloorPercent", 2m);
        _leverage = GetInt("Binance:Leverage", 10);
        _maxPositions = GetInt("OpportunityPaper:MaxOpenPositions", 5);
        _maximumHoldingHours = GetInt("OpportunityPaper:MaximumHoldingHours", 36);
        _cooldownHours = GetInt("OpportunityPaper:CooldownHours", 6);
        _startTime = DateTime.UtcNow;
    }

    private void ValidatePaperOnly()
    {
        var configuredPaperOnly = bool.TryParse(_config["Safety:PaperOnly"], out var paperOnly) && paperOnly;
        var enabled = bool.TryParse(_config["OpportunityPaper:Enabled"], out var paperEnabled) && paperEnabled;
        if (!configuredPaperOnly || !enabled || !BinanceService.PaperOnly || _binance.CanPlaceOrders)
            throw new InvalidOperationException("La tercera instancia requiere todas las barreras PAPER ONLY activas.");
        if (_initialBalance <= 0 || _riskPerTrade is <= 0 or > 2m)
            throw new InvalidOperationException("Balance o riesgo PAPER dinámico inválido.");
        if (_maxPositions is < 1 or > 5 || _leverage is < 1 or > 20)
            throw new InvalidOperationException("Máximo de posiciones o apalancamiento fuera de límites PAPER.");
        if (_stopLossPercent <= 0 || _takeProfitPercent <= 0 ||
            _trailingStopPercent <= 0 || _trailingActivationPercent <= 0)
            throw new InvalidOperationException("Protecciones PAPER dinámicas inválidas.");
        if (_profitLockActivationPercent <= 0 || _profitLockRetraceFraction is <= 0m or >= 1m ||
            _profitLockBreakevenFloorPercent < 0 || _profitLockBreakevenFloorPercent >= _profitLockActivationPercent)
            throw new InvalidOperationException("Parámetros de bloqueo de ganancias PAPER inválidos.");
    }

    private void RestoreState()
    {
        try
        {
            var path = StatePath();
            if (!File.Exists(path))
                return;
            var state = JsonSerializer.Deserialize<OpportunityPaperState>(File.ReadAllText(path));
            if (state is null || state.Version != StateVersion || state.InitialBalance != _initialBalance)
            {
                throw new InvalidOperationException("Estado PAPER dinámico incompatible; no se reinicia el balance.");
            }

            var expectedBalance = state.InitialBalance;
            foreach (var trade in state.Trades)
            {
                expectedBalance = Math.Max(0, expectedBalance + trade.PnlAbsolute);
                if (Math.Abs(expectedBalance - trade.BalanceAfter) > 0.00000001m)
                    throw new InvalidOperationException("Historial PAPER inconsistente; requiere revisión.");
            }
            if (Math.Abs(expectedBalance - state.Balance) > 0.00000001m ||
                state.Positions.Select(p => p.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).Count() != state.Positions.Count ||
                state.Positions.Any(p => p.EntryPrice <= 0 || p.MarginUsed <= 0 ||
                    p.Direction is not (SignalType.Long or SignalType.Short) ||
                    p.LastProcessedCandleTime >= OpportunityCandleRecovery.Hour(DateTime.UtcNow)))
                throw new InvalidOperationException("Estado PAPER inconsistente; recuperación detenida.");

            _startTime = state.StartTime;
            _balance = state.Balance;
            _peakEquity = state.PeakEquity;
            _maxDrawdownPercent = state.MaxDrawdownPercent;
            _trades.AddRange(state.Trades);
            foreach (var position in state.Positions)
                _positions[position.Symbol] = position;
            _logger.LogInformation(
                "Estado PAPER dinámico restaurado | Balance ${Balance:F2} | Pos {Positions} | Trades {Trades}",
                _balance,
                _positions.Count,
                _trades.Count);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("No se pudo restaurar con seguridad el estado PAPER dinámico.", ex);
        }
    }

    private void SaveState()
    {
        try
        {
            var path = StatePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var state = new OpportunityPaperState
            {
                Version = StateVersion,
                StartTime = _startTime,
                LastUpdate = DateTime.UtcNow,
                InitialBalance = _initialBalance,
                Balance = _balance,
                PeakEquity = _peakEquity,
                MaxDrawdownPercent = _maxDrawdownPercent,
                Positions = _positions.Values.ToList(),
                Trades = _trades.ToList()
            };
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "No se pudo guardar el estado PAPER dinámico");
            throw;
        }
    }

    private bool IsCoolingDown(string symbol)
    {
        var lastExit = _trades
            .Where(trade => trade.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
            .Select(trade => trade.ExitTime)
            .DefaultIfEmpty(DateTime.MinValue)
            .Max();
        return DateTime.UtcNow - lastExit < TimeSpan.FromHours(_cooldownHours);
    }

    private void LogStartup(TelegramTestResult telegram)
    {
        _logger.LogInformation("=== TERCERA INSTANCIA | OPORTUNIDADES PAPER ONLY ===");
        _logger.LogInformation(
            "Balance ${Balance:F2} | Riesgo {Risk}% | Pos {Max} | {Leverage}x | SL {SL}% | TP {TP}% | Trailing {Trail}%/{Activation}% | " +
            "Bloqueo ganancia: activa @{LockActivation}%, protege {RetracePct}% del pico, piso {Floor}%",
            _balance,
            _riskPerTrade,
            _maxPositions,
            _leverage,
            _stopLossPercent,
            _takeProfitPercent,
            _trailingStopPercent,
            _trailingActivationPercent,
            _profitLockActivationPercent,
            (1m - _profitLockRetraceFraction) * 100m,
            _profitLockBreakevenFloorPercent);
        _logger.LogInformation("Telegram: {Status} | Periodo {Start:u} -> {End:u}", telegram.Message, _startTime, _endTime);
        Console.WriteLine("\n*** OPORTUNIDADES DINÁMICAS PAPER ONLY - CERO ÓRDENES REALES ***\n");
    }

    private decimal LeveragedPnl(SignalType direction, decimal entry, decimal price) =>
        direction == SignalType.Long
            ? (price / entry - 1m) * 100m * _leverage
            : (entry - price) / entry * 100m * _leverage;

    private decimal RoundTripCostPercent() =>
        (_feePercent + _slippagePercent) * 2m * _leverage;

    private TimeSpan NextWakeDelay()
    {
        var now = DateTime.UtcNow;
        var next = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 10, DateTimeKind.Utc)
            .AddHours(1);
        var untilEnd = _endTime - now;
        var untilNext = next - now;
        if (untilEnd <= TimeSpan.Zero)
            return TimeSpan.FromMilliseconds(1);
        return untilEnd < untilNext ? untilEnd : untilNext;
    }

    private static string StatePath() =>
        Path.Combine(AppContext.BaseDirectory, "data", "opportunity_paper_state.json");

    private static FileStream AcquireStateLock()
    {
        var path = StatePath() + ".lock";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private decimal GetDecimal(string key, decimal fallback)
    {
        var raw = _config[key];
        return decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
    }

    private int GetInt(string key, int fallback) =>
        int.TryParse(_config[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
}
