using Binance.Net;
using Binance.Net.Clients;
using Binance.Net.Enums;
using Futuros.Bot.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Exchange;

public class BinanceService
{
    private readonly BinanceRestClient _client;
    private readonly ILogger<BinanceService> _logger;
    private readonly IConfiguration _config;

    public const bool PaperOnly = true;
    public bool IsTestnet { get; }
    public bool CanPlaceOrders => false;

    public BinanceService(IConfiguration config, ILogger<BinanceService> logger)
    {
        _config = config;
        _logger = logger;

        IsTestnet = bool.Parse(config["Binance:UseTestnet"] ?? "true");

        _client = new BinanceRestClient(options =>
        {
            if (IsTestnet)
            {
                options.Environment = BinanceEnvironment.Testnet;
            }
        });
    }

    public List<string> GetSymbols()
    {
        var symbols = _config.GetSection("Binance:Symbols").Get<List<string>>();
        return symbols ?? ["BTCUSDT"];
    }

    public decimal GetOrderQuantity(string symbol)
    {
        var qty = _config[$"Binance:OrderQuantities:{symbol}"];
        return qty != null ? decimal.Parse(qty) : 0.01m;
    }

    public async Task<List<CandleData>> GetKlinesAsync(string symbol, KlineInterval interval, int limit = 500)
    {
        var result = await _client.UsdFuturesApi.ExchangeData.GetKlinesAsync(symbol, interval, limit: limit);

        if (!result.Success)
        {
            _logger.LogError("[{Symbol}] Error obteniendo klines: {Error}", symbol, result.Error?.Message);
            return [];
        }

        return result.Data.Select(k => new CandleData
        {
            OpenTime = k.OpenTime,
            Open = k.OpenPrice,
            High = k.HighPrice,
            Low = k.LowPrice,
            Close = k.ClosePrice,
            Volume = k.Volume
        }).ToList();
    }

    public async Task<List<CandleData>> GetHistoricalKlinesAsync(string symbol, KlineInterval interval, DateTime startTime, DateTime? endTime = null)
    {
        var allCandles = new List<CandleData>();
        var currentStart = startTime;
        var end = endTime ?? DateTime.UtcNow;

        while (currentStart < end)
        {
            var result = await _client.UsdFuturesApi.ExchangeData.GetKlinesAsync(
                symbol, interval, startTime: currentStart, endTime: end, limit: 1500);

            if (!result.Success || !result.Data.Any())
                break;

            var candles = result.Data.Select(k => new CandleData
            {
                OpenTime = k.OpenTime,
                Open = k.OpenPrice,
                High = k.HighPrice,
                Low = k.LowPrice,
                Close = k.ClosePrice,
                Volume = k.Volume
            }).ToList();

            allCandles.AddRange(candles);
            currentStart = candles.Last().OpenTime.AddSeconds(1);

            await Task.Delay(100);
        }

        return allCandles;
    }

    public async Task<decimal> GetCurrentPriceAsync(string symbol)
    {
        var result = await _client.UsdFuturesApi.ExchangeData.GetPriceAsync(symbol);
        if (!result.Success)
            throw new InvalidOperationException($"[{symbol}] Cotización no disponible; no se calcula equity: {result.Error?.Message}");
        if (result.Data.Timestamp is not DateTime timestamp || DateTime.UtcNow - timestamp > TimeSpan.FromSeconds(60) || timestamp > DateTime.UtcNow.AddSeconds(10))
            throw new InvalidOperationException($"[{symbol}] Cotización obsoleta; no se calcula equity.");
        return Services.PaperExecution.ValidPrice(result.Data.Price);
    }

    public async Task<decimal> GetPaperEntryPriceAsync(string symbol, SignalType direction, decimal maximumSpread, CancellationToken ct)
    {
        var result = await _client.UsdFuturesApi.ExchangeData.GetBookPriceAsync(symbol, ct: ct);
        if (!result.Success) throw new InvalidOperationException($"[{symbol}] Libro no disponible; entrada PAPER rechazada.");
        var bid = Services.PaperExecution.ValidPrice(result.Data.BestBidPrice);
        var ask = Services.PaperExecution.ValidPrice(result.Data.BestAskPrice);
        if (ask < bid || (ask / bid - 1m) * 100m > maximumSpread ||
            result.Data.Timestamp is not DateTime timestamp || DateTime.UtcNow - timestamp > TimeSpan.FromSeconds(30) || timestamp > DateTime.UtcNow.AddSeconds(10))
            throw new InvalidOperationException($"[{symbol}] Spread/frescura del libro fuera de límites; entrada PAPER rechazada.");
        return direction == SignalType.Long ? ask : bid;
    }

    /// <summary>
    /// Calcula el ajuste porcentual sobre el margen por funding durante una
    /// posicion paper. Un funding positivo lo paga el long y lo recibe el short.
    /// Usa exclusivamente el endpoint publico de historial de funding.
    /// </summary>
    public async Task<decimal> GetFundingAdjustmentPercentAsync(
        string symbol,
        DateTime startTime,
        DateTime endTime,
        SignalType direction,
        int leverage,
        CancellationToken ct = default,
        bool requireSuccess = false)
    {
        if (endTime <= startTime || leverage <= 0)
            return 0;

        var result = await _client.UsdFuturesApi.ExchangeData.GetFundingRatesAsync(
            symbol,
            startTime,
            endTime,
            limit: 1000,
            ct: ct);

        if (!result.Success)
        {
            if (requireSuccess)
                throw new InvalidOperationException($"[{symbol}] Funding no disponible; no se confirma el cierre PAPER: {result.Error?.Message}");
            _logger.LogWarning(
                "[{Symbol}] No se pudo contabilizar funding paper: {Error}",
                symbol,
                result.Error?.Message);
            return 0;
        }

        var accumulatedRate = result.Data.Sum(item => item.FundingRate);
        var directionMultiplier = direction == SignalType.Long ? -1m : 1m;
        return accumulatedRate * 100m * leverage * directionMultiplier;
    }

    public KlineInterval ParseInterval(string interval) => interval.ToLower() switch
    {
        "1m" => KlineInterval.OneMinute,
        "3m" => KlineInterval.ThreeMinutes,
        "5m" => KlineInterval.FiveMinutes,
        "15m" => KlineInterval.FifteenMinutes,
        "30m" => KlineInterval.ThirtyMinutes,
        "1h" => KlineInterval.OneHour,
        "4h" => KlineInterval.FourHour,
        "1d" => KlineInterval.OneDay,
        _ => KlineInterval.FifteenMinutes
    };

}
