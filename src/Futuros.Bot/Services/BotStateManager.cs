using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Services;

/// <summary>
/// Persiste el estado del bot (posiciones, balance, historial) a un archivo JSON.
/// Permite recuperar el estado tras un reinicio.
/// </summary>
public class BotStateManager
{
    private readonly string _stateFile;
    private readonly ILogger<TradingBot> _logger;
    private readonly object _lock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public BotStateManager(string dataDir, ILogger<TradingBot> logger)
    {
        _logger = logger;
        Directory.CreateDirectory(dataDir);
        _stateFile = Path.Combine(dataDir, "bot_state.json");
    }

    public void Save(BotState state)
    {
        lock (_lock)
        {
            var json = JsonSerializer.Serialize(state, JsonOptions);
            // Escribir a archivo temporal y renombrar para evitar corrupción
            var tempFile = _stateFile + ".tmp";
            File.WriteAllText(tempFile, json);
            File.Move(tempFile, _stateFile, overwrite: true);
        }
    }

    public BotState? Load()
    {
        if (!File.Exists(_stateFile))
            return null;

        try
        {
            var json = File.ReadAllText(_stateFile);
            var state = JsonSerializer.Deserialize<BotState>(json, JsonOptions);
            if (state != null)
                _logger.LogInformation("Estado restaurado: Balance ${Balance:F2} | Posiciones: {Pos} | Trades: {Trades}",
                    state.Balance, state.Positions.Count(p => p.Direction != null), state.TotalTrades);
            return state;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Estado PAPER ilegible; se detiene para proteger el balance y las posiciones.", ex);
        }
    }

    public void Delete()
    {
        if (File.Exists(_stateFile))
            File.Delete(_stateFile);
    }
}

public class BotState
{
    public string StrategyName { get; set; } = "";
    public string Interval { get; set; } = "";
    public List<string> Symbols { get; set; } = new();
    public decimal Balance { get; set; }
    public decimal PeakBalance { get; set; }
    public decimal MaxDrawdown { get; set; }
    public int TotalTrades { get; set; }
    public int Wins { get; set; }
    public decimal TotalPnl { get; set; }
    public DateTime StartTime { get; set; }
    public DateTime LastUpdate { get; set; }
    public List<PositionState> Positions { get; set; } = new();
    public List<PaperTrade> TradeHistory { get; set; } = new();

    public bool Matches(string strategyName, string interval, IReadOnlyList<string> symbols) =>
        string.Equals(StrategyName, strategyName, StringComparison.Ordinal) &&
        string.Equals(Interval, interval, StringComparison.OrdinalIgnoreCase) &&
        Symbols.SequenceEqual(symbols, StringComparer.OrdinalIgnoreCase);
}

public class PositionState
{
    public string Symbol { get; set; } = "";
    public string? Direction { get; set; }
    public decimal EntryPrice { get; set; }
    public DateTime EntryTime { get; set; }
    public decimal PeakPnl { get; set; }
    public decimal Quantity { get; set; }
    public decimal MarginUsed { get; set; }
    public decimal DynamicSL { get; set; }
    public int CooldownRemaining { get; set; }
    public DateTime LastProcessedCandleTime { get; set; }
}
