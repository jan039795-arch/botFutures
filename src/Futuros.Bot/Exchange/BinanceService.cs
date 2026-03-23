using Binance.Net;
using Binance.Net.Clients;
using Binance.Net.Enums;
using Binance.Net.Objects;
using CryptoExchange.Net.Authentication;
using Futuros.Bot.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Exchange;

public class BinanceService
{
    private readonly BinanceRestClient _client;
    private readonly ILogger<BinanceService> _logger;
    private readonly IConfiguration _config;
    private readonly int _leverage;

    public BinanceService(IConfiguration config, ILogger<BinanceService> logger)
    {
        _config = config;
        _logger = logger;
        _leverage = int.Parse(config["Binance:Leverage"] ?? "20");

        var useTestnet = bool.Parse(config["Binance:UseTestnet"] ?? "true");
        var apiKey = config["Binance:ApiKey"] ?? "";
        var apiSecret = config["Binance:ApiSecret"] ?? "";

        _client = new BinanceRestClient(options =>
        {
            options.ApiCredentials = new ApiCredentials(apiKey, apiSecret);
            if (useTestnet)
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

    public async Task<bool> SetLeverageAsync(string symbol)
    {
        var result = await _client.UsdFuturesApi.Account.ChangeInitialLeverageAsync(symbol, _leverage);
        if (!result.Success)
        {
            _logger.LogError("[{Symbol}] Error configurando apalancamiento: {Error}", symbol, result.Error?.Message);
            return false;
        }
        _logger.LogInformation("[{Symbol}] Apalancamiento configurado: {Leverage}x", symbol, _leverage);
        return true;
    }

    public async Task<bool> PlaceMarketOrderAsync(string symbol, OrderSide side)
    {
        var qty = GetOrderQuantity(symbol);
        var result = await _client.UsdFuturesApi.Trading.PlaceOrderAsync(
            symbol, side, FuturesOrderType.Market, quantity: qty);

        if (!result.Success)
        {
            _logger.LogError("[{Symbol}] Error orden {Side}: {Error}", symbol, side, result.Error?.Message);
            return false;
        }

        _logger.LogInformation("[{Symbol}] Orden {Side} ejecutada: {OrderId} qty:{Qty}",
            symbol, side, result.Data.Id, qty);
        return true;
    }

    public async Task<bool> ClosePositionAsync(string symbol)
    {
        var positionResult = await _client.UsdFuturesApi.Account.GetPositionInformationAsync(symbol);
        if (!positionResult.Success) return false;

        var position = positionResult.Data.FirstOrDefault(p => p.Quantity != 0);
        if (position == null) return true;

        var side = position.Quantity > 0 ? OrderSide.Sell : OrderSide.Buy;
        var qty = Math.Abs(position.Quantity);

        var result = await _client.UsdFuturesApi.Trading.PlaceOrderAsync(
            symbol, side, FuturesOrderType.Market, quantity: qty, reduceOnly: true);

        if (!result.Success)
        {
            _logger.LogError("[{Symbol}] Error cerrando posicion: {Error}", symbol, result.Error?.Message);
            return false;
        }

        _logger.LogInformation("[{Symbol}] Posicion cerrada: {Side} {Qty}", symbol, side, qty);
        return true;
    }

    public async Task<decimal> GetCurrentPriceAsync(string symbol)
    {
        var result = await _client.UsdFuturesApi.ExchangeData.GetPriceAsync(symbol);
        return result.Success ? result.Data.Price : 0;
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
