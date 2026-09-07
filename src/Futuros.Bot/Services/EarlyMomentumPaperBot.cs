using System.Globalization;
using System.Text.Json;
using Binance.Net.Enums;
using Futuros.Bot.Exchange;
using Futuros.Bot.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Services;

public sealed record EarlyMomentumWatch
{
    public string Symbol { get; init; } = "";
    public DateTime FirstSeen { get; init; }
    public DateTime LastSeen { get; set; }
    public DateTime LastCandleTime { get; set; }
    public decimal LastOpenInterestUsd { get; set; }
    public decimal LastOpenInterestQuantity { get; set; }
    public DateTime LastOpenInterestTime { get; set; }
    public decimal LastScore { get; set; }
}

public sealed record EarlyMomentumPosition
{
    public decimal StopLossPercent { get; init; }
    public decimal TakeProfitPercent { get; init; }
    public decimal AtrPercent { get; init; }
    public decimal SpreadPercent { get; init; }
    public string StrategyVersion { get; init; } = "legacy";
    public string Symbol { get; init; } = "";
    public decimal EntryPrice { get; init; }
    public DateTime EntryTime { get; init; }
    public decimal Quantity { get; init; }
    public decimal MarginUsed { get; init; }
    public decimal PeakPnlPercent { get; set; }
    public DateTime LastProcessedCandleTime { get; set; }
    public decimal EntryScore { get; init; }
    public decimal EntryOpenInterestGrowthPercent { get; init; }
    public string EntryReason { get; init; } = "";
}

public sealed record EarlyMomentumTrade
{
    public string ExecutionVersion { get; init; } = "legacy";
    public string StrategyVersion { get; init; } = "legacy";
    public DateTime? RecordedAt { get; init; }
    public decimal EntryScore { get; init; }
    public decimal EntryOpenInterestGrowthPercent { get; init; }
    public decimal AtrPercent { get; init; }
    public decimal SpreadPercent { get; init; }
    public decimal StopLossPercent { get; init; }
    public decimal TakeProfitPercent { get; init; }
    public string EntryReason { get; init; } = "";
    public string Symbol { get; init; } = "";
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
    public bool BothLevelsTouched { get; init; }
}

public sealed record EarlyMomentumState
{
    public string Version { get; init; } = "EARLY-MOMENTUM-PAPER-V1";
    public DateTime StartTime { get; init; }
    public DateTime LastUpdate { get; init; }
    public DateTime LastScanTime { get; init; }
    public decimal InitialBalance { get; init; }
    public decimal Balance { get; init; }
    public decimal PeakEquity { get; init; }
    public decimal MaxDrawdownPercent { get; init; }
    public List<EarlyMomentumWatch> Watches { get; init; } = [];
    public List<EarlyMomentumPosition> Positions { get; init; } = [];
    public List<EarlyMomentumTrade> Trades { get; init; } = [];
    public List<EarlyMomentumMetrics> LastSetups { get; init; } = [];
}

/// <summary>
/// Cuarta cartera PAPER. Busca aceleración temprana en velas cerradas de 15m,
/// espera otra vela y crecimiento de interés abierto. Nunca coloca órdenes.
/// </summary>
public sealed class EarlyMomentumPaperBot
{
    private const string StateVersion = "EARLY-MOMENTUM-PAPER-V1";
    private readonly EarlyMomentumScannerService _scanner;
    private readonly BinanceService _binance;
    private readonly NotificationService _notifications;
    private readonly IConfiguration _config;
    private readonly ILogger<EarlyMomentumPaperBot> _logger;
    private readonly Dictionary<string, EarlyMomentumWatch> _watches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EarlyMomentumPosition> _positions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<EarlyMomentumTrade> _trades = [];
    private List<EarlyMomentumMetrics> _lastSetups = [];
    private decimal _initialBalance, _balance, _peakEquity, _maxDrawdown;
    private decimal _risk, _stop, _take, _trailing, _trailingActivation;
    private decimal _fee, _slippage, _minimumOiGrowth;
    private int _leverage, _maximumHoldingHours, _watchMinutes;
    private DateTime _startTime, _endTime, _lastScanTime;

    public EarlyMomentumPaperBot(EarlyMomentumScannerService scanner, BinanceService binance,
        NotificationService notifications, IConfiguration config, ILogger<EarlyMomentumPaperBot> logger)
    {
        _scanner = scanner;
        _binance = binance;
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
        _endTime = _startTime.AddDays((double)GetDecimal("EarlyMomentum:ForwardTestDays", 7m));
        _endTime = PaperExecution.TestEnd(_config["PaperUpgrade:EndTimeUtc"], _endTime);
        _logger.LogInformation("=== CUARTA INSTANCIA | MOMENTUM TEMPRANO 15m | PAPER ONLY ===");
        _logger.LogInformation("Balance ${Balance:F2} | Riesgo {Risk}% | 1 posición | {Leverage}x | SL {Stop}% | TP {Take}% | OI mínimo {OI}% | Fin {End:u}",
            _balance, _risk, _leverage, _stop, _take, _minimumOiGrowth, _endTime);
        _notifications.SendAlert("Momentum temprano PAPER iniciado",
            $"${_balance:F2} virtuales | 15m | Riesgo {_risk}% | una posición | Fin {_endTime:u}");

        while (!cancellationToken.IsCancellationRequested && DateTime.UtcNow < _endTime)
        {
            try
            {
                await ManagePositionsAsync(cancellationToken);
                var observations = await _scanner.ScanAsync(cancellationToken);
                ProcessObservations(observations);
                await UpdateEquityAsync(cancellationToken);
                SaveState();
                PrintSummary();
                await Task.Delay(NextWakeDelay(), cancellationToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error en momentum temprano PAPER; reintento en un minuto");
                _notifications.SendAlert("Error momentum temprano PAPER", ex.Message);
                await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
            }
        }
        await CloseAllAtMarketAsync("Fin de forward test", CancellationToken.None);
        await UpdateEquityAsync(CancellationToken.None);
        SaveState();
        PrintSummary(final: true);
    }

    private void ProcessObservations(IReadOnlyList<EarlyMomentumMetrics> observations)
    {
        var now = DateTime.UtcNow;
        _lastScanTime = now;
        _lastSetups = observations.Where(x => x.IsSetup).Take(10).ToList();
        foreach (var stale in _watches.Values.Where(w => now - w.LastSeen > TimeSpan.FromMinutes(_watchMinutes))
                     .Select(w => w.Symbol).ToList())
            _watches.Remove(stale);

        foreach (var item in observations.Where(x => x.IsSetup))
        {
            if (item.OpenInterestQuantity <= 0 || item.OpenInterestTime != item.CandleTime.AddMinutes(15) ||
                now - item.OpenInterestTime >= TimeSpan.FromMinutes(15)) continue;
            if (!_watches.TryGetValue(item.Symbol, out var watch))
            {
                watch = new EarlyMomentumWatch
                {
                    Symbol = item.Symbol, FirstSeen = now, LastSeen = now,
                    LastCandleTime = item.CandleTime,
                    LastOpenInterestQuantity = item.OpenInterestQuantity, LastOpenInterestTime = item.OpenInterestTime,
                    LastOpenInterestUsd = item.OpenInterestUsd, LastScore = item.Score
                };
                _watches[item.Symbol] = watch;
                _logger.LogInformation("[{Symbol}] VIGILANCIA TEMPRANA | Score {Score:F1} | {Reason}", item.Symbol, item.Score, item.Reason);
                _notifications.SendAlert("Vigilancia momentum PAPER", $"{item.Symbol} | Score {item.Score:F1}\n{item.Reason}");
                continue;
            }
            watch.LastSeen = now;
            if (item.CandleTime <= watch.LastCandleTime) continue;
            var oiGrowth = item.CandleTime - watch.LastCandleTime == TimeSpan.FromMinutes(15)
                ? PaperExecution.OpenInterestGrowth(watch.LastOpenInterestQuantity, watch.LastOpenInterestTime,
                    item.OpenInterestQuantity, item.OpenInterestTime, item.CandleTime, now) : decimal.MinValue;
            if (_positions.Count == 0 && item.IsTechnicalConfirmation &&
                oiGrowth >= _minimumOiGrowth && !IsCoolingDown(item.Symbol))
            {
                OpenPosition(item, oiGrowth);
                _watches.Remove(item.Symbol);
                break;
            }
            watch.LastCandleTime = item.CandleTime;
            watch.LastOpenInterestUsd = item.OpenInterestUsd;
            watch.LastOpenInterestQuantity = item.OpenInterestQuantity;
            watch.LastOpenInterestTime = item.OpenInterestTime;
            watch.LastScore = item.Score;
        }
    }

    private void OpenPosition(EarlyMomentumMetrics item, decimal oiGrowth)
    {
        if (item.Price <= 0 || item.AtrPercent <= 0 || DateTime.UtcNow - item.QuoteTime > TimeSpan.FromSeconds(60) ||
            item.SpreadPercent > GetDecimal("EarlyMomentum:MaximumSpreadPercent", 0.10m) ||
            !PaperExecution.EntryAllowed(_balance, _trades.Select(t => (t.ExitTime, t.PnlAbsolute)),
                GetDecimal("EarlyMomentum:MaxDailyLossPercent", 1m), DateTime.UtcNow))
        { _logger.LogInformation("[{Symbol}] Entrada omitida: frescura, spread o límite diario", item.Symbol); return; }
        var (stop, take, margin) = PaperExecution.VolatilityRisk(_balance, _risk, item.AtrPercent,
            _leverage, _stop, RoundTripCost(), GetDecimal("EarlyMomentum:AtrStopMultiplier", 1m));
        if (take < RoundTripCost() * 4m) return;
        if (margin <= 0) return;
        var position = new EarlyMomentumPosition
        {
            StopLossPercent = stop, TakeProfitPercent = take, AtrPercent = item.AtrPercent,
            SpreadPercent = item.SpreadPercent, StrategyVersion = PaperExecution.Version,
            Symbol = item.Symbol, EntryPrice = item.Price, EntryTime = DateTime.UtcNow,
            Quantity = margin * _leverage / item.Price, MarginUsed = margin,
            LastProcessedCandleTime = item.CandleTime, PeakPnlPercent = 0,
            EntryScore = item.Score, EntryOpenInterestGrowthPercent = oiGrowth,
            EntryReason = item.Reason
        };
        _positions[item.Symbol] = position;
        SaveState();
        _logger.LogInformation("[{Symbol}] PAPER TEMPRANO ABIERTO Long @ {Price} | Margen ${Margin:F2} | OI {OI:+0.00;-0.00}% | {Reason}",
            item.Symbol, item.Price, margin, oiGrowth, item.Reason);
        _notifications.SendTradeNotification($"[PAPER TEMPRANO] ABIERTO Long {item.Symbol}",
            $"Entrada {item.Price} | Margen ${margin:F2} | OI {oiGrowth:+0.00;-0.00}%\n{item.Reason}", true);
    }

    private async Task ManagePositionsAsync(CancellationToken cancellationToken)
    {
        var end = Floor15(DateTime.UtcNow);
        foreach (var position in _positions.Values.ToList())
        {
            var first = position.LastProcessedCandleTime == DateTime.MinValue
                ? Floor15(position.EntryTime) : position.LastProcessedCandleTime.AddMinutes(15);
            if (first >= end) continue;
            var candles = (await _binance.GetHistoricalKlinesAsync(position.Symbol,
                    KlineInterval.FifteenMinutes, first, end))
                .Where(c => c.OpenTime >= first && c.OpenTime < end).OrderBy(c => c.OpenTime).ToList();
            var byTime = candles.ToDictionary(c => c.OpenTime);
            for (var expected = first; expected < end; expected = expected.AddMinutes(15))
                if (!byTime.ContainsKey(expected))
                    throw new InvalidOperationException($"[{position.Symbol}] Falta vela 15m {expected:u}; checkpoint no avanza.");
            foreach (var candle in candles)
            {
                var stop = position.StopLossPercent > 0 ? position.StopLossPercent : _stop;
                var take = position.TakeProfitPercent > 0 ? position.TakeProfitPercent : _take;
                var fill = PaperExecution.Evaluate(candle, position.EntryTime, position.EntryPrice, SignalType.Long,
                    _leverage, position.PeakPnlPercent, stop, take,
                    position.StrategyVersion == PaperExecution.Version ? stop : _trailing,
                    position.StrategyVersion == PaperExecution.Version ? stop : _trailingActivation);
                var exitPrice = fill.Price;
                var gross = fill.Gross;
                var reason = fill.Reason;
                if (reason is null && candle.OpenTime.AddMinutes(15) - position.EntryTime >= TimeSpan.FromHours(_maximumHoldingHours))
                { exitPrice = candle.Close; reason = "Tiempo máximo"; }
                if (reason is not null)
                {
                    await ClosePositionAsync(position, exitPrice!.Value, gross, reason,
                        candle.OpenTime, fill.Ambiguous, cancellationToken);
                    break;
                }
                position.LastProcessedCandleTime = candle.OpenTime;
                position.PeakPnlPercent = fill.Peak;
                SaveState();
            }
        }
    }

    private async Task ClosePositionAsync(EarlyMomentumPosition position, decimal exitPrice,
        decimal grossPnl, string reason, DateTime candleTime, bool bothLevels,
        CancellationToken cancellationToken, DateTime? explicitExitTime = null)
    {
        var exitTime = explicitExitTime ?? candleTime.AddMinutes(15);
        var funding = await _binance.GetFundingAdjustmentPercentAsync(position.Symbol,
            position.EntryTime, exitTime, SignalType.Long, _leverage, cancellationToken, requireSuccess: true);
        var net = grossPnl - RoundTripCost() + funding;
        var pnl = position.MarginUsed * net / 100m;
        _balance = Math.Max(0, _balance + pnl);
        _trades.Add(new EarlyMomentumTrade
        {
            ExecutionVersion = PaperExecution.Version, StrategyVersion = position.StrategyVersion,
            RecordedAt = DateTime.UtcNow, EntryScore = position.EntryScore,
            EntryOpenInterestGrowthPercent = position.EntryOpenInterestGrowthPercent,
            EntryReason = position.EntryReason, AtrPercent = position.AtrPercent,
            SpreadPercent = position.SpreadPercent, StopLossPercent = position.StopLossPercent, TakeProfitPercent = position.TakeProfitPercent,
            Symbol = position.Symbol, EntryTime = position.EntryTime, ExitTime = exitTime,
            EntryPrice = position.EntryPrice, ExitPrice = exitPrice, GrossPnlPercent = grossPnl,
            FundingPercent = funding, CostPercent = RoundTripCost(), NetPnlPercent = net,
            PnlAbsolute = pnl, BalanceAfter = _balance, ExitReason = reason,
            ExitCandleOpenTime = candleTime, BothLevelsTouched = bothLevels
        });
        _positions.Remove(position.Symbol);
        SaveState();
        _logger.LogInformation("[{Symbol}] PAPER TEMPRANO CERRADO | {Reason} | Neto {Net:F2}% (${Pnl:F2}) | Balance ${Balance:F2}",
            position.Symbol, reason, net, pnl, _balance);
        _notifications.SendTradeNotification($"[PAPER TEMPRANO] CERRADO {position.Symbol}",
            $"{reason} | Neto {net:F2}% | PnL ${pnl:F2} | Balance ${_balance:F2}", pnl > 0);
    }

    private async Task CloseAllAtMarketAsync(string reason, CancellationToken cancellationToken)
    {
        foreach (var position in _positions.Values.ToList())
        {
            var price = await _binance.GetCurrentPriceAsync(position.Symbol);
            PaperExecution.ValidPrice(price);
            await ClosePositionAsync(position, price, LeveragedPnl(position.EntryPrice, price),
                reason, Floor15(DateTime.UtcNow), false, cancellationToken, DateTime.UtcNow);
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
            unrealized += position.MarginUsed * (LeveragedPnl(position.EntryPrice, price) - RoundTripCost()) / 100m;
        }
        var equity = Math.Max(0, _balance + unrealized);
        var audited = PaperEquityAudit.Record(_balance, equity);
        _logger.LogInformation("{Version} | DD etapa {DD:F2}% | PnL etapa {Pnl:F2}", PaperExecution.Version, audited.MaxDrawdown, _balance - audited.StartBalance);
        _peakEquity = Math.Max(_peakEquity, equity);
        var drawdown = _peakEquity > 0 ? (_peakEquity - equity) / _peakEquity * 100m : 0;
        _maxDrawdown = Math.Max(_maxDrawdown, drawdown);
    }

    private void LoadSettings()
    {
        _initialBalance = GetDecimal("EarlyMomentum:InitialBalance", 3500m);
        _balance = _peakEquity = _initialBalance;
        _risk = GetDecimal("EarlyMomentum:RiskPerTradePercent", 0.25m);
        _stop = GetDecimal("EarlyMomentum:StopLossPercent", 6m);
        _take = GetDecimal("EarlyMomentum:TakeProfitPercent", 12m);
        _trailing = GetDecimal("EarlyMomentum:TrailingStopPercent", 2.5m);
        _trailingActivation = GetDecimal("EarlyMomentum:TrailingActivationPercent", 5m);
        _minimumOiGrowth = GetDecimal("EarlyMomentum:MinimumOpenInterestGrowthPercent", 0.25m);
        _fee = GetDecimal("RiskManagement:FeePercent", 0.04m);
        _slippage = GetDecimal("Backtest:SlippagePercentPerSide", 0.03m);
        _leverage = GetInt("Binance:Leverage", 10);
        _maximumHoldingHours = GetInt("EarlyMomentum:MaximumHoldingHours", 12);
        _watchMinutes = GetInt("EarlyMomentum:WatchMinutes", 90);
        _startTime = DateTime.UtcNow;
    }

    private void ValidatePaperOnly()
    {
        var paperOnly = bool.TryParse(_config["Safety:PaperOnly"], out var safe) && safe;
        var enabled = bool.TryParse(_config["EarlyMomentum:Enabled"], out var on) && on;
        if (!paperOnly || !enabled || !BinanceService.PaperOnly || _binance.CanPlaceOrders)
            throw new InvalidOperationException("Momentum temprano requiere todas las barreras PAPER ONLY.");
        if (_initialBalance <= 0 || _risk is <= 0 or > 0.5m || _leverage is < 1 or > 10)
            throw new InvalidOperationException("Balance, riesgo o apalancamiento temprano fuera de límites.");
        if (_stop <= 0 || _take <= 0 || _trailing <= 0 || _trailingActivation <= 0 || _minimumOiGrowth < 0)
            throw new InvalidOperationException("Protecciones de momentum temprano inválidas.");
    }

    private void RestoreState()
    {
        var path = StatePath();
        if (!File.Exists(path)) return;
        var state = JsonSerializer.Deserialize<EarlyMomentumState>(File.ReadAllText(path))
                    ?? throw new InvalidOperationException("Estado de momentum temprano vacío.");
        if (state.Version != StateVersion || state.InitialBalance != _initialBalance)
            throw new InvalidOperationException("Estado de momentum temprano incompatible; no se reinicia balance.");
        var expected = state.InitialBalance;
        foreach (var trade in state.Trades)
        {
            expected = Math.Max(0, expected + trade.PnlAbsolute);
            if (Math.Abs(expected - trade.BalanceAfter) > 0.00000001m)
                throw new InvalidOperationException("Historial de momentum temprano inconsistente.");
        }
        if (Math.Abs(expected - state.Balance) > 0.00000001m || state.Positions.Count > 1 ||
            state.Positions.Select(p => p.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).Count() != state.Positions.Count)
            throw new InvalidOperationException("Estado de momentum temprano inconsistente.");
        _startTime = state.StartTime; _balance = state.Balance; _peakEquity = state.PeakEquity;
        _maxDrawdown = state.MaxDrawdownPercent; _lastScanTime = state.LastScanTime;
        _trades.AddRange(state.Trades); _lastSetups = state.LastSetups;
        foreach (var watch in state.Watches) _watches[watch.Symbol] = watch;
        foreach (var position in state.Positions) _positions[position.Symbol] = position;
        _logger.LogInformation("Estado temprano restaurado | ${Balance:F2} | Vig {Watches} | Pos {Positions} | Trades {Trades}",
            _balance, _watches.Count, _positions.Count, _trades.Count);
    }

    private void SaveState()
    {
        var path = StatePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var state = new EarlyMomentumState
        {
            StartTime = _startTime, LastUpdate = DateTime.UtcNow, LastScanTime = _lastScanTime,
            InitialBalance = _initialBalance, Balance = _balance, PeakEquity = _peakEquity,
            MaxDrawdownPercent = _maxDrawdown, Watches = _watches.Values.ToList(),
            Positions = _positions.Values.ToList(), Trades = _trades.ToList(), LastSetups = _lastSetups
        };
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, path, true);
    }

    private bool IsCoolingDown(string symbol) => DateTime.UtcNow - _trades.Where(t =>
            t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)).Select(t => t.ExitTime)
        .DefaultIfEmpty(DateTime.MinValue).Max() < TimeSpan.FromHours(6);

    private void PrintSummary(bool final = false)
    {
        var wins = _trades.Count(t => t.PnlAbsolute > 0);
        var rate = _trades.Count > 0 ? (decimal)wins / _trades.Count * 100m : 0;
        _logger.LogInformation("{Prefix} MOMENTUM TEMPRANO PAPER | ${Balance:F2} ({Return:+0.00;-0.00;0.00}%) | Vig {Watches} | Pos {Positions}/1 | W/T {Wins}/{Trades} ({Rate:F1}%) | DD {DD:F2}% {Suffix}",
            final ? "=== FINAL" : "---", _balance, (_balance / _initialBalance - 1m) * 100m,
            _watches.Count, _positions.Count, wins, _trades.Count, rate, _maxDrawdown, final ? "===" : "---");
    }

    private decimal LeveragedPnl(decimal entry, decimal price) => (price / entry - 1m) * 100m * _leverage;
    private decimal PriceAtPnl(decimal entry, decimal pnl) => entry * (1m + pnl / 100m / _leverage);
    private decimal RoundTripCost() => (_fee + _slippage) * 2m * _leverage;
    private static DateTime Floor15(DateTime time) => new(time.Year, time.Month, time.Day,
        time.Hour, time.Minute / 15 * 15, 0, DateTimeKind.Utc);
    private TimeSpan NextWakeDelay()
    {
        var now = DateTime.UtcNow;
        var next = Floor15(now).AddMinutes(5);
        while (next <= now) next = next.AddMinutes(5);
        var delay = next.AddSeconds(10) - now;
        var untilEnd = _endTime - now;
        return untilEnd <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : TimeSpan.FromTicks(Math.Min(delay.Ticks, untilEnd.Ticks));
    }
    private static string StatePath() => Path.Combine(AppContext.BaseDirectory, "data", "early_momentum_state.json");
    private static FileStream AcquireStateLock()
    {
        var path = StatePath() + ".lock";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    private decimal GetDecimal(string key, decimal fallback) => decimal.TryParse(_config[key],
        NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : fallback;
    private int GetInt(string key, int fallback) => int.TryParse(_config[key],
        NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;
}
