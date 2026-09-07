using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Services;

public sealed record OpportunityCandidate
{
    public string Symbol { get; init; } = "";
    public string Classification { get; init; } = "OBSERVAR";
    public string Direction { get; init; } = "NEUTRAL";
    public decimal LastPrice { get; init; }
    public decimal Change24hPercent { get; init; }
    public decimal Return4hPercent { get; init; }
    public decimal Return12hPercent { get; init; }
    public decimal Rsi14 { get; init; }
    public decimal RelativeVolume { get; init; }
    public decimal AtrPercent { get; init; }
    public decimal DistanceFrom24hExtremePercent { get; init; }
    public decimal QuoteVolume24h { get; init; }
    public decimal FundingPercent { get; init; }
    public decimal MarkIndexBasisPercent { get; init; }
    public decimal OpenInterestUsd { get; init; }
    public decimal Score { get; init; }
    public string Reason { get; init; } = "";
}

public sealed record OpportunityScanReport
{
    public DateTime GeneratedAtUtc { get; init; }
    public int FuturesEvaluated { get; init; }
    public int DetailedCandidates { get; init; }
    public List<OpportunityCandidate> Candidates { get; init; } = [];
}

/// <summary>
/// Escáner de solo lectura para contratos perpetuos USDT de Binance Futures.
/// Descubre símbolos fuera del portafolio, pero nunca abre posiciones ni llama
/// endpoints privados. Los movimientos extremos se etiquetan para no perseguirlos.
/// </summary>
public sealed class OpportunityScannerService
{
    private const string ApiBase = "https://fapi.binance.com";
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    private readonly IConfiguration _config;
    private readonly NotificationService _notifications;
    private readonly ILogger<OpportunityScannerService> _logger;

    public OpportunityScannerService(
        IConfiguration config,
        NotificationService notifications,
        ILogger<OpportunityScannerService> logger)
    {
        _config = config;
        _notifications = notifications;
        _logger = logger;
    }

    public async Task<OpportunityScanReport> ScanAsync(
        bool notifyTelegram,
        CancellationToken cancellationToken = default)
    {
        var minimumQuoteVolume = GetDecimal("OpportunityScanner:MinimumQuoteVolume24h", 20_000_000m);
        var maximumDetailedCandidates = GetInt("OpportunityScanner:MaximumDetailedCandidates", 20);
        var tickers = await GetTickersAsync(cancellationToken);
        var liquid = tickers
            .Where(t => t.Symbol.EndsWith("USDT", StringComparison.OrdinalIgnoreCase) &&
                t.QuoteVolume >= minimumQuoteVolume)
            .ToList();

        var positiveCount = Math.Max(6, maximumDetailedCandidates / 2);
        var negativeCount = Math.Max(4, maximumDetailedCandidates / 3);
        var selected = liquid
            .Where(t => t.ChangePercent >= 2m)
            .OrderByDescending(t => t.ChangePercent)
            .Take(positiveCount)
            .Concat(liquid
                .Where(t => t.ChangePercent <= -2m)
                .OrderBy(t => t.ChangePercent)
                .Take(negativeCount))
            .Concat(liquid
                .Where(t => Math.Abs(t.ChangePercent) >= 3m)
                .OrderByDescending(t => t.QuoteVolume)
                .Take(4))
            .GroupBy(t => t.Symbol, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderByDescending(t => Math.Abs(t.ChangePercent))
            .Take(maximumDetailedCandidates)
            .ToList();

        var candidates = new List<OpportunityCandidate>();
        foreach (var ticker in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var candidate = await AnalyzeTickerAsync(ticker, cancellationToken);
                if (candidate is not null)
                    candidates.Add(candidate);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    "[{Symbol}] Escaneo omitido ({ExceptionType})",
                    ticker.Symbol,
                    ex.GetType().Name);
            }

            await Task.Delay(60, cancellationToken);
        }

        var report = new OpportunityScanReport
        {
            GeneratedAtUtc = DateTime.UtcNow,
            FuturesEvaluated = liquid.Count,
            DetailedCandidates = candidates.Count,
            Candidates = candidates
                .OrderByDescending(ClassificationPriority)
                .ThenByDescending(candidate => candidate.Score)
                .ToList()
        };

        var previous = LoadPreviousReport();
        await SaveReportAsync(report, cancellationToken);
        if (notifyTelegram)
            NotifyNewActionableCandidates(report, previous);

        return report;
    }

    private async Task<OpportunityCandidate?> AnalyzeTickerAsync(
        TickerSnapshot ticker,
        CancellationToken cancellationToken)
    {
        using var candleDocument = await GetJsonAsync(
            $"/fapi/v1/klines?symbol={Uri.EscapeDataString(ticker.Symbol)}&interval=1h&limit=200",
            cancellationToken);
        var candles = ParseClosedCandles(candleDocument.RootElement);
        if (candles.Count < 30)
            return null;

        using var premiumDocument = await GetJsonAsync(
            $"/fapi/v1/premiumIndex?symbol={Uri.EscapeDataString(ticker.Symbol)}",
            cancellationToken);
        var premium = premiumDocument.RootElement;
        var markPrice = ReadDecimal(premium, "markPrice");
        var indexPrice = ReadDecimal(premium, "indexPrice");
        var fundingPercent = ReadDecimal(premium, "lastFundingRate") * 100m;

        decimal openInterestUsd = 0;
        try
        {
            using var interestDocument = await GetJsonAsync(
                $"/fapi/v1/openInterest?symbol={Uri.EscapeDataString(ticker.Symbol)}",
                cancellationToken);
            openInterestUsd = ReadDecimal(interestDocument.RootElement, "openInterest") * markPrice;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(
                "[{Symbol}] Open interest no disponible ({ExceptionType})",
                ticker.Symbol,
                ex.GetType().Name);
        }

        var last = candles[^1];
        if (DateTime.UtcNow - last.OpenTime.AddHours(1) > TimeSpan.FromMinutes(65))
            throw new InvalidOperationException($"[{ticker.Symbol}] Señal horaria obsoleta.");
        var return4h = ReturnPercent(candles, 4);
        var return12h = ReturnPercent(candles, 12);
        var rsi = CalculateRsi(candles.Select(c => c.Close).ToList(), 14);
        var priorVolumes = candles.Skip(Math.Max(0, candles.Count - 21)).Take(20).ToList();
        var averageVolume = priorVolumes.Count > 0 ? priorVolumes.Average(c => c.Volume) : 0;
        var relativeVolume = averageVolume > 0 ? last.Volume / averageVolume : 0;
        var recent = candles.TakeLast(24).ToList();
        var high24h = recent.Max(c => c.High);
        var low24h = recent.Min(c => c.Low);
        var fromHigh = high24h > 0 ? (last.Close / high24h - 1m) * 100m : 0;
        var fromLow = low24h > 0 ? (last.Close / low24h - 1m) * 100m : 0;
        var atrPercent = CalculateAtrPercent(candles, 14);
        var basisPercent = indexPrice > 0 ? (markPrice / indexPrice - 1m) * 100m : 0;

        var classification = Classify(
            ticker.ChangePercent,
            return4h,
            rsi,
            relativeVolume,
            fromHigh,
            fromLow,
            fundingPercent,
            basisPercent,
            atrPercent);
        var direction = classification.Contains("LONG", StringComparison.Ordinal)
            ? "LONG"
            : classification.Contains("SHORT", StringComparison.Ordinal) ? "SHORT" : "NEUTRAL";
        var extremeDistance = direction == "SHORT" ? fromLow : fromHigh;
        var score = Score(
            ticker.ChangePercent,
            return4h,
            relativeVolume,
            ticker.QuoteVolume,
            fundingPercent,
            basisPercent,
            classification);

        return new OpportunityCandidate
        {
            Symbol = ticker.Symbol,
            Classification = classification,
            Direction = direction,
            LastPrice = ticker.LastPrice,
            Change24hPercent = ticker.ChangePercent,
            Return4hPercent = return4h,
            Return12hPercent = return12h,
            Rsi14 = rsi,
            RelativeVolume = relativeVolume,
            AtrPercent = atrPercent,
            DistanceFrom24hExtremePercent = extremeDistance,
            QuoteVolume24h = ticker.QuoteVolume,
            FundingPercent = fundingPercent,
            MarkIndexBasisPercent = basisPercent,
            OpenInterestUsd = openInterestUsd,
            Score = score,
            Reason = Reason(
                classification,
                ticker.ChangePercent,
                return4h,
                rsi,
                relativeVolume,
                fundingPercent,
                basisPercent)
        };
    }

    private static string Classify(
        decimal change24h,
        decimal return4h,
        decimal rsi,
        decimal relativeVolume,
        decimal fromHigh,
        decimal fromLow,
        decimal fundingPercent,
        decimal basisPercent,
        decimal atrPercent)
    {
        var extreme = Math.Abs(change24h) >= 30m || rsi is >= 85m or <= 15m ||
            relativeVolume >= 5m || Math.Abs(fundingPercent) >= 0.25m ||
            Math.Abs(basisPercent) >= 2m || atrPercent >= 10m;
        if (extreme)
            return "EXTENDIDA / SOLO OBSERVAR";

        var actionableLong = change24h is >= 4m and <= 20m && return4h is >= 1.5m and <= 10m &&
            rsi is >= 55m and <= 78m && relativeVolume is >= 1.30m and <= 4m &&
            fromHigh >= -4m && Math.Abs(fundingPercent) <= 0.15m &&
            Math.Abs(basisPercent) <= 1m;
        if (actionableLong)
            return "OPORTUNIDAD LONG";

        var actionableShort = change24h is >= -20m and <= -4m && return4h is >= -10m and <= -1.5m &&
            rsi is >= 22m and <= 45m && relativeVolume is >= 1.30m and <= 4m &&
            fromLow <= 4m && Math.Abs(fundingPercent) <= 0.15m &&
            Math.Abs(basisPercent) <= 1m;
        if (actionableShort)
            return "OPORTUNIDAD SHORT";

        var pullbackLong = change24h >= 8m && return4h is >= -4m and <= 2m &&
            rsi is >= 45m and <= 68m && fromHigh is >= -12m and <= -3m &&
            relativeVolume <= 2.5m;
        if (pullbackLong)
            return "PULLBACK LONG EN OBSERVACIÓN";

        var pullbackShort = change24h <= -8m && return4h is >= -2m and <= 4m &&
            rsi is >= 32m and <= 55m && fromLow is >= 3m and <= 12m &&
            relativeVolume <= 2.5m;
        if (pullbackShort)
            return "PULLBACK SHORT EN OBSERVACIÓN";

        return "OBSERVAR";
    }

    private static decimal Score(
        decimal change24h,
        decimal return4h,
        decimal relativeVolume,
        decimal quoteVolume,
        decimal fundingPercent,
        decimal basisPercent,
        string classification)
    {
        var momentum = Math.Min(20m, Math.Abs(change24h)) * 1.2m +
            Math.Min(10m, Math.Abs(return4h)) * 2m;
        var volume = Math.Min(4m, relativeVolume) * 4m;
        var liquidity = (decimal)Math.Clamp(Math.Log10((double)Math.Max(1m, quoteVolume)) - 7d, 0d, 3d) * 4m;
        var penalty = Math.Abs(fundingPercent) * 20m + Math.Abs(basisPercent) * 4m;
        var classBonus = classification.StartsWith("OPORTUNIDAD", StringComparison.Ordinal) ? 25m :
            classification.StartsWith("PULLBACK", StringComparison.Ordinal) ? 10m :
            classification.StartsWith("EXTENDIDA", StringComparison.Ordinal) ? -20m : 0m;
        return Math.Round(momentum + volume + liquidity - penalty + classBonus, 2);
    }

    private static string Reason(
        string classification,
        decimal change24h,
        decimal return4h,
        decimal rsi,
        decimal relativeVolume,
        decimal fundingPercent,
        decimal basisPercent) =>
        $"{classification}: 24h {change24h:+0.00;-0.00;0.00}%, 4h {return4h:+0.00;-0.00;0.00}%, " +
        $"RSI {rsi:F1}, vol {relativeVolume:F2}x, funding {fundingPercent:+0.000;-0.000;0.000}%, " +
        $"base marca/índice {basisPercent:+0.00;-0.00;0.00}%";

    private void NotifyNewActionableCandidates(
        OpportunityScanReport report,
        OpportunityScanReport? previous)
    {
        var previousClasses = previous?.Candidates.ToDictionary(
            candidate => candidate.Symbol,
            candidate => candidate.Classification,
            StringComparer.OrdinalIgnoreCase) ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var actionable = report.Candidates
            .Where(candidate => candidate.Classification.StartsWith("OPORTUNIDAD", StringComparison.Ordinal))
            .Where(candidate => !previousClasses.TryGetValue(candidate.Symbol, out var oldClass) ||
                !string.Equals(oldClass, candidate.Classification, StringComparison.Ordinal))
            .Take(3)
            .ToList();
        if (actionable.Count == 0)
            return;

        var lines = actionable.Select(candidate =>
            $"{candidate.Symbol} {candidate.Direction} | 24h {candidate.Change24hPercent:+0.0;-0.0;0.0}% | " +
            $"4h {candidate.Return4hPercent:+0.0;-0.0;0.0}% | RSI {candidate.Rsi14:F0} | Vol {candidate.RelativeVolume:F1}x");
        _notifications.SendAlert(
            "Escáner PAPER: oportunidad nueva",
            string.Join("\n", lines) + "\nSolo señal; no se abrió ninguna orden.");
    }

    private async Task<List<TickerSnapshot>> GetTickersAsync(CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync("/fapi/v1/ticker/24hr", cancellationToken);
        var tickers = new List<TickerSnapshot>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            var symbol = element.GetProperty("symbol").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(symbol))
                continue;
            tickers.Add(new TickerSnapshot(
                symbol,
                ReadDecimal(element, "lastPrice"),
                ReadDecimal(element, "priceChangePercent"),
                ReadDecimal(element, "quoteVolume")));
        }

        return tickers;
    }

    private static async Task<JsonDocument> GetJsonAsync(
        string path,
        CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync(ApiBase + path, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static List<HourlyCandle> ParseClosedCandles(JsonElement root)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var result = new List<HourlyCandle>();
        foreach (var row in root.EnumerateArray())
        {
            if (row.GetArrayLength() < 7 || row[6].GetInt64() >= now)
                continue;
            result.Add(new HourlyCandle(
                DateTimeOffset.FromUnixTimeMilliseconds(row[0].GetInt64()).UtcDateTime,
                ParseDecimal(row[2].GetString()),
                ParseDecimal(row[3].GetString()),
                ParseDecimal(row[4].GetString()),
                ParseDecimal(row[5].GetString())));
        }

        return result;
    }

    private static decimal ReturnPercent(IReadOnlyList<HourlyCandle> candles, int bars)
    {
        var previousIndex = candles.Count - 1 - bars;
        if (previousIndex < 0 || candles[previousIndex].Close <= 0)
            return 0;
        return (candles[^1].Close / candles[previousIndex].Close - 1m) * 100m;
    }

    private static decimal CalculateRsi(IReadOnlyList<decimal> closes, int period)
    {
        if (closes.Count <= period)
            return 50m;

        decimal averageGain = 0;
        decimal averageLoss = 0;
        for (var i = 1; i <= period; i++)
        {
            var change = closes[i] - closes[i - 1];
            averageGain += Math.Max(0, change);
            averageLoss += Math.Max(0, -change);
        }
        averageGain /= period;
        averageLoss /= period;

        for (var i = period + 1; i < closes.Count; i++)
        {
            var change = closes[i] - closes[i - 1];
            averageGain = (averageGain * (period - 1) + Math.Max(0, change)) / period;
            averageLoss = (averageLoss * (period - 1) + Math.Max(0, -change)) / period;
        }

        if (averageLoss == 0)
            return averageGain > 0 ? 100m : 50m;
        var relativeStrength = averageGain / averageLoss;
        return 100m - 100m / (1m + relativeStrength);
    }

    private static decimal CalculateAtrPercent(IReadOnlyList<HourlyCandle> candles, int period)
    {
        if (candles.Count <= period || candles[^1].Close <= 0)
            return 0;
        var ranges = new List<decimal>();
        for (var i = candles.Count - period; i < candles.Count; i++)
        {
            var previousClose = candles[i - 1].Close;
            ranges.Add(Math.Max(
                candles[i].High - candles[i].Low,
                Math.Max(Math.Abs(candles[i].High - previousClose), Math.Abs(candles[i].Low - previousClose))));
        }
        return ranges.Average() / candles[^1].Close * 100m;
    }

    private OpportunityScanReport? LoadPreviousReport()
    {
        try
        {
            var path = ReportPath();
            return File.Exists(path)
                ? JsonSerializer.Deserialize<OpportunityScanReport>(File.ReadAllText(path))
                : null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("No se pudo leer el escaneo previo ({ExceptionType})", ex.GetType().Name);
            return null;
        }
    }

    private static async Task SaveReportAsync(
        OpportunityScanReport report,
        CancellationToken cancellationToken)
    {
        var path = ReportPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(
            path,
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }),
            cancellationToken);
    }

    private static string ReportPath() =>
        Path.Combine(AppContext.BaseDirectory, "data", "opportunity_scan.json");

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

    private static int ClassificationPriority(OpportunityCandidate candidate) =>
        candidate.Classification.StartsWith("OPORTUNIDAD", StringComparison.Ordinal) ? 3 :
        candidate.Classification.StartsWith("PULLBACK", StringComparison.Ordinal) ? 2 :
        candidate.Classification.StartsWith("EXTENDIDA", StringComparison.Ordinal) ? 1 : 0;

    private static decimal ReadDecimal(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
            ? value.ValueKind == JsonValueKind.Number
                ? value.GetDecimal()
                : ParseDecimal(value.GetString())
            : 0m;

    private static decimal ParseDecimal(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0m;

    private sealed record TickerSnapshot(
        string Symbol,
        decimal LastPrice,
        decimal ChangePercent,
        decimal QuoteVolume);

    private sealed record HourlyCandle(
        DateTime OpenTime,
        decimal High,
        decimal Low,
        decimal Close,
        decimal Volume);
}
