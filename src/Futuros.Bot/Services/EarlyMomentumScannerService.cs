using System.Globalization;
using System.Text.Json;
using Futuros.Bot.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Services;

public sealed class EarlyMomentumScannerService
{
    private const string ApiBase = "https://fapi.binance.com";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly IConfiguration _config;
    private readonly ILogger<EarlyMomentumScannerService> _logger;

    public EarlyMomentumScannerService(IConfiguration config, ILogger<EarlyMomentumScannerService> logger)
    {
        _config = config;
        _logger = logger;
    }

    public async Task<List<EarlyMomentumMetrics>> ScanAsync(CancellationToken cancellationToken)
    {
        var minVolume = GetDecimal("EarlyMomentum:MinimumQuoteVolume24h", 20_000_000m);
        var maxCandidates = GetInt("EarlyMomentum:MaximumDetailedCandidates", 35);
        using var tickerDocument = await GetJsonAsync("/fapi/v1/ticker/24hr", cancellationToken);
        var eligible = tickerDocument.RootElement.EnumerateArray()
            .Select(element => new Ticker(
                element.GetProperty("symbol").GetString() ?? "",
                ReadDecimal(element, "lastPrice"),
                ReadDecimal(element, "priceChangePercent"),
                ReadDecimal(element, "quoteVolume")))
            .Where(t => t.Symbol.EndsWith("USDT", StringComparison.OrdinalIgnoreCase) &&
                        t.QuoteVolume >= minVolume && t.Change24h is >= 1m and <= 30m)
            .ToList();
        var momentumSlots = Math.Max(1, maxCandidates * 2 / 3);
        var liquiditySlots = Math.Max(0, maxCandidates - momentumSlots);
        var tickers = eligible
            .OrderByDescending(t => t.Change24h)
            .ThenByDescending(t => t.QuoteVolume)
            .Take(momentumSlots)
            .Concat(eligible.OrderByDescending(t => t.QuoteVolume).Take(liquiditySlots))
            .DistinctBy(t => t.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var results = new List<EarlyMomentumMetrics>();
        foreach (var ticker in tickers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var candlesDocument = await GetJsonAsync(
                    $"/fapi/v1/klines?symbol={Uri.EscapeDataString(ticker.Symbol)}&interval=15m&limit=100", cancellationToken);
                var candles = ParseClosedCandles(candlesDocument.RootElement);
                if (candles.Count < 30) continue;
                using var premiumDocument = await GetJsonAsync(
                    $"/fapi/v1/premiumIndex?symbol={Uri.EscapeDataString(ticker.Symbol)}", cancellationToken);
                var premium = premiumDocument.RootElement;
                var mark = ReadDecimal(premium, "markPrice");
                var index = ReadDecimal(premium, "indexPrice");
                var funding = ReadDecimal(premium, "lastFundingRate") * 100m;
                decimal openInterestUsd = 0, openInterestQuantity = 0;
                DateTime openInterestTime = default;
                try
                {
                    using var interestDocument = await GetJsonAsync(
                        $"/futures/data/openInterestHist?symbol={Uri.EscapeDataString(ticker.Symbol)}&period=15m&limit=2", cancellationToken);
                    var boundary = candles[^1].OpenTime.AddMinutes(15);
                    foreach (var point in interestDocument.RootElement.EnumerateArray())
                    {
                        var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(point.GetProperty("timestamp").GetInt64()).UtcDateTime;
                        if (timestamp != boundary) continue;
                        openInterestTime = timestamp;
                        openInterestQuantity = ReadDecimal(point, "sumOpenInterest");
                        openInterestUsd = ReadDecimal(point, "sumOpenInterestValue");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug("[{Symbol}] OI temprano no disponible ({Type})", ticker.Symbol, ex.GetType().Name);
                }
                using var book = await GetJsonAsync($"/fapi/v1/ticker/bookTicker?symbol={Uri.EscapeDataString(ticker.Symbol)}", cancellationToken);
                var bid = ReadDecimal(book.RootElement, "bidPrice");
                var ask = ReadDecimal(book.RootElement, "askPrice");
                if (bid <= 0 || ask < bid) continue;
                var quoteTime = DateTimeOffset.FromUnixTimeMilliseconds(book.RootElement.GetProperty("time").GetInt64()).UtcDateTime;
                if (DateTime.UtcNow - quoteTime > TimeSpan.FromSeconds(30)) continue;
                results.Add(EarlyMomentumAnalyzer.Analyze(ticker.Symbol, candles, ask,
                    ticker.Change24h, ticker.QuoteVolume, funding,
                    index > 0 ? (mark / index - 1m) * 100m : 0, openInterestUsd) with
                    { OpenInterestQuantity = openInterestQuantity, OpenInterestTime = openInterestTime,
                        SpreadPercent = (ask / bid - 1m) * 100m, QuoteTime = quoteTime });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("[{Symbol}] Escaneo 15m omitido ({Type})", ticker.Symbol, ex.GetType().Name);
            }
            await Task.Delay(40, cancellationToken);
        }
        return results.OrderByDescending(r => r.IsTechnicalConfirmation)
            .ThenByDescending(r => r.IsSetup).ThenByDescending(r => r.Score).ToList();
    }

    private static async Task<JsonDocument> GetJsonAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync(ApiBase + path, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static List<CandleData> ParseClosedCandles(JsonElement root)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var result = new List<CandleData>();
        foreach (var row in root.EnumerateArray())
        {
            if (row.GetArrayLength() < 7 || row[6].GetInt64() >= now) continue;
            result.Add(new CandleData
            {
                OpenTime = DateTimeOffset.FromUnixTimeMilliseconds(row[0].GetInt64()).UtcDateTime,
                Open = ParseDecimal(row[1].GetString()), High = ParseDecimal(row[2].GetString()),
                Low = ParseDecimal(row[3].GetString()), Close = ParseDecimal(row[4].GetString()),
                Volume = ParseDecimal(row[5].GetString())
            });
        }
        return result;
    }

    private decimal GetDecimal(string key, decimal fallback) =>
        decimal.TryParse(_config[key], NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : fallback;
    private int GetInt(string key, int fallback) =>
        int.TryParse(_config[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;
    private static decimal ReadDecimal(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ?
            value.ValueKind == JsonValueKind.Number ? value.GetDecimal() : ParseDecimal(value.GetString()) : 0;
    private static decimal ParseDecimal(string? raw) =>
        decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : 0;
    private sealed record Ticker(string Symbol, decimal Price, decimal Change24h, decimal QuoteVolume);
}
