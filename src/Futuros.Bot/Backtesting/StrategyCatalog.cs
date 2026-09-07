using Futuros.Bot.Models;
using Futuros.Bot.Strategies;

namespace Futuros.Bot.Backtesting;

public sealed record StrategyCandidate(
    string Id,
    string Family,
    string Description,
    Func<IStrategy> Factory);

public sealed record BacktestProfile(
    string Id,
    string Description,
    BacktestOptions Options);

/// <summary>
/// Espacio de búsqueda deliberadamente pequeño. Evita un grid combinatorio enorme
/// y conserva variantes interpretables que también pueden trasladarse a producción.
/// </summary>
public static class StrategyCatalog
{
    public static IReadOnlyList<StrategyCandidate> CreateCandidates(string? familyFilter = null)
    {
        var candidates = new List<StrategyCandidate>
        {
            new("ema-9-21", "ema", "EMA 9/21", () => new EmaCrossoverStrategy(9, 21)),
            new("ema-13-34", "ema", "EMA 13/34", () => new EmaCrossoverStrategy(13, 34)),
            new("ema-21-55", "ema", "EMA 21/55", () => new EmaCrossoverStrategy(21, 55)),

            new("rsi-7-25-75", "rsi", "RSI 7 (25/75)", () => new RsiStrategy(7, 25, 75)),
            new("rsi-14-25-75", "rsi", "RSI 14 (25/75)", () => new RsiStrategy(14, 25, 75)),
            new("rsi-14-30-70", "rsi", "RSI 14 (30/70)", () => new RsiStrategy(14, 30, 70)),

            new("bb-20-2", "bollinger", "Bollinger 20 / 2.0σ", () => new BollingerBandsStrategy(20, 2.0)),
            new("bb-20-2.5", "bollinger", "Bollinger 20 / 2.5σ", () => new BollingerBandsStrategy(20, 2.5)),
            new("bb-30-2.5", "bollinger", "Bollinger 30 / 2.5σ", () => new BollingerBandsStrategy(30, 2.5)),

            new("macd-8-21-5", "macd", "MACD 8/21/5", () => new MacdStrategy(8, 21, 5)),
            new("macd-12-26-9", "macd", "MACD 12/26/9", () => new MacdStrategy(12, 26, 9)),

            new("st-10-3", "supertrend", "Supertrend 10 / 3.0", () => new SupertrendStrategy(10, 3.0)),
            new("st-14-3.5", "supertrend", "Supertrend 14 / 3.5", () => new SupertrendStrategy(14, 3.5)),
            new("st-21-4", "supertrend", "Supertrend 21 / 4.0", () => new SupertrendStrategy(21, 4.0)),

            new("triple-ema-rsi", "triple", "Triple EMA + RSI", () => new TripleEmaRsiStrategy()),

            new("active-9-34", "active-trend", "Active Trend 9/34, ADX 18, volumen 0.5",
                () => new ActiveTrendStrategy(9, 34, 18m, 0.5m, 1m, 1.4m)),
            new("active-13-34", "active-trend", "Active Trend 13/34, ADX 18, volumen 0.6",
                () => new ActiveTrendStrategy(13, 34, 18m, 0.6m, 2m, 1.35m)),
            new("active-13-55", "active-trend", "Active Trend 13/55, ADX 20, volumen 0.6",
                () => new ActiveTrendStrategy(13, 55, 20m, 0.6m, 2m, 1.30m)),
            new("active-21-55", "active-trend", "Active Trend 21/55, ADX 20, volumen 0.7",
                () => new ActiveTrendStrategy(21, 55, 20m, 0.7m, 3m, 1.25m)),

            new("analog-h6", "analog", "Régimen + analogías (6 velas)",
                () => new RegimeAnalogStrategy(6, 40, 0.60m, 0.18m)),
            new("analog-h12", "analog", "Régimen + analogías (12 velas)",
                () => new RegimeAnalogStrategy(12, 40, 0.60m, 0.20m)),

            new("triple-candle-gate", "candle-gate", "Triple EMA + filtro cuantitativo de velas",
                () => new CandleGateStrategy(new TripleEmaRsiStrategy())),
            new("supertrend-candle-gate", "candle-gate", "Supertrend + filtro cuantitativo de velas",
                () => new CandleGateStrategy(new SupertrendStrategy())),

            new("donchian-20-10", "donchian", "Donchian 20/10, ADX 20",
                () => new DonchianBreakoutStrategy(20, 10, 20m, 0.8m)),
            new("donchian-40-15", "donchian", "Donchian 40/15, ADX 20",
                () => new DonchianBreakoutStrategy(40, 15, 20m, 0.8m)),
            new("donchian-55-20", "donchian", "Donchian 55/20, ADX 25",
                () => new DonchianBreakoutStrategy(55, 20, 25m, 1.0m)),

            new("pullback-20-50", "pullback", "Pullback EMA 20/50, ADX 20",
                () => new TrendPullbackStrategy(20, 50, 20m, 0.6m)),
            new("pullback-21-55", "pullback", "Pullback EMA 21/55, ADX 20",
                () => new TrendPullbackStrategy(21, 55, 20m, 0.6m)),
            new("pullback-13-34", "pullback", "Pullback EMA 13/34, ADX 25",
                () => new TrendPullbackStrategy(13, 34, 25m, 0.8m))
        };

        var normalized = NormalizeFamily(familyFilter);
        return normalized == "all"
            ? candidates
            : candidates.Where(c => c.Family == normalized || c.Id == normalized).ToList();
    }

    public static IReadOnlyList<BacktestProfile> CreateProfiles(BacktestOptions baseOptions) =>
    [
        new("balanced", "Balanceado", baseOptions),
        new("defensive", "Defensivo: menor pérdida y salida más rápida", baseOptions with
        {
            StopLossPercent = Math.Max(2m, baseOptions.StopLossPercent * 0.75m),
            TakeProfitPercent = Math.Max(4m, baseOptions.TakeProfitPercent * 0.70m),
            TrailingActivationPercent = Math.Max(2m, baseOptions.TrailingActivationPercent * 0.70m),
            TrailingStopPercent = Math.Max(1m, baseOptions.TrailingStopPercent * 0.75m)
        }),
        new("trend", "Tendencial: deja correr movimientos amplios", baseOptions with
        {
            StopLossPercent = baseOptions.StopLossPercent * 1.20m,
            TakeProfitPercent = baseOptions.TakeProfitPercent * 1.35m,
            TrailingActivationPercent = baseOptions.TrailingActivationPercent * 1.20m,
            TrailingStopPercent = baseOptions.TrailingStopPercent * 1.20m
        }),
        new("wide-volatility", "Volatilidad alta: menor tamaño y stop más amplio", baseOptions with
        {
            StopLossPercent = Math.Max(18m, baseOptions.StopLossPercent * 2.25m),
            TakeProfitPercent = Math.Max(28m, baseOptions.TakeProfitPercent * 1.90m),
            TrailingActivationPercent = Math.Max(12m, baseOptions.TrailingActivationPercent * 1.50m),
            TrailingStopPercent = Math.Max(6m, baseOptions.TrailingStopPercent * 1.50m)
        })
    ];

    public static string NormalizeFamily(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "all";
        return value.Trim().ToLowerInvariant() switch
        {
            "all" or "todas" or "todos" => "all",
            "ema" => "ema",
            "rsi" => "rsi",
            "bb" or "bollinger" or "bollingerbands" => "bollinger",
            "macd" => "macd",
            "st" or "supertrend" => "supertrend",
            "triple" or "tripleema" => "triple",
            "active" or "active-trend" or "momentum" or "activo" => "active-trend",
            "analog" or "analogias" or "candles" or "velas" => "analog",
            "gate" or "candle-gate" or "filtro-velas" => "candle-gate",
            "donchian" or "breakout" or "ruptura" => "donchian",
            "pullback" or "retroceso" => "pullback",
            var other => other
        };
    }
}
