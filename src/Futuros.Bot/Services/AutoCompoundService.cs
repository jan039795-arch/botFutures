using Binance.Net;
using Binance.Net.Clients;
using Binance.Net.Objects;
using CryptoExchange.Net.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Services;

public class AutoCompoundService
{
    private readonly ILogger<AutoCompoundService> _logger;
    private readonly IConfiguration _config;
    private readonly NotificationService _notifications;
    private readonly BinanceRestClient _client;

    // State
    private decimal _totalCompounded;
    private decimal _estimatedEarnings;
    private int _compoundCount;

    public AutoCompoundService(IConfiguration config, NotificationService notifications,
        ILogger<AutoCompoundService> logger)
    {
        _config = config;
        _notifications = notifications;
        _logger = logger;

        var apiKey = config["Binance:ApiKey"] ?? "";
        var apiSecret = config["Binance:ApiSecret"] ?? "";
        var useTestnet = bool.Parse(config["Binance:UseTestnet"] ?? "true");

        _client = new BinanceRestClient(options =>
        {
            options.ApiCredentials = new ApiCredentials(apiKey, apiSecret);
            if (useTestnet)
                options.Environment = BinanceEnvironment.Testnet;
        });
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var paperMode = bool.Parse(_config["PaperTrading:Enabled"] ?? "true");
        var threshold = decimal.Parse(_config["AutoCompound:Threshold"] ?? "50");
        var checkIntervalMin = int.Parse(_config["AutoCompound:CheckIntervalMinutes"] ?? "60");
        var targetAsset = _config["AutoCompound:TargetAsset"] ?? "USDT";

        _totalCompounded = 0;
        _estimatedEarnings = 0;
        _compoundCount = 0;

        var apyRates = new Dictionary<string, decimal>
        {
            ["USDT"] = 2.5m,
            ["BTC"] = 1.2m,
            ["ETH"] = 2.0m,
            ["BNB"] = 3.5m,
            ["SOL"] = 5.0m
        };

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n  ╔══════════════════════════════════════════════╗");
        Console.WriteLine($"  ║     AUTO-COMPOUND SERVICE {(paperMode ? "[PAPER]" : "[LIVE]"),-10}       ║");
        Console.WriteLine($"  ╚══════════════════════════════════════════════╝");
        Console.ResetColor();
        Console.WriteLine($"  Asset:     {targetAsset}");
        Console.WriteLine($"  Threshold: ${threshold:F2} (minimo para compound)");
        Console.WriteLine($"  Check:     cada {checkIntervalMin} min");
        Console.WriteLine($"  APY est:   {apyRates.GetValueOrDefault(targetAsset, 2.0m)}%");
        Console.WriteLine();

        _logger.LogInformation("=== Auto-Compound iniciado === Target: {Asset} | Threshold: ${Thr:F2} | Check: {Min}min",
            targetAsset, threshold, checkIntervalMin);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (paperMode)
                    await RunPaperCheck(targetAsset, threshold, apyRates);
                else
                    await RunLiveCheck(targetAsset, threshold);

                var nextCheck = DateTime.Now.AddMinutes(checkIntervalMin);
                _logger.LogInformation("[COMPOUND] Proximo check: {Next:HH:mm} | Total compuesto: ${Total:F2} | Earnings est: ${Earn:F4}",
                    nextCheck, _totalCompounded, _estimatedEarnings);

                Console.Write($"\r  COMPOUND | Total: ${_totalCompounded:F2} | Earnings: ${_estimatedEarnings:F4} | Compounds: {_compoundCount} | Next: {nextCheck:HH:mm}  ");

                await Task.Delay(TimeSpan.FromMinutes(checkIntervalMin), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[COMPOUND] Error");
                await Task.Delay(30000, ct);
            }
        }

        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n  === AUTO-COMPOUND REPORTE FINAL ===");
        Console.ResetColor();
        Console.WriteLine($"  Total compuesto: ${_totalCompounded:F2}");
        Console.WriteLine($"  Earnings estimados: ${_estimatedEarnings:F4}");
        Console.WriteLine($"  Operaciones: {_compoundCount}");

        _notifications.SendAlert("Auto-Compound Detenido",
            $"Total: ${_totalCompounded:F2} | Earnings: ${_estimatedEarnings:F4}");
    }

    private async Task RunPaperCheck(string asset, decimal threshold,
        Dictionary<string, decimal> apyRates)
    {
        decimal availableBalance = 0;
        try
        {
            var balanceResult = await _client.UsdFuturesApi.Account.GetBalancesAsync();
            if (balanceResult.Success)
            {
                var usdtBalance = balanceResult.Data.FirstOrDefault(b => b.Asset == "USDT");
                availableBalance = usdtBalance?.AvailableBalance ?? 0;
                _logger.LogInformation("[COMPOUND] Balance futuros disponible: ${Bal:F2}", availableBalance);
            }
            else
            {
                _logger.LogWarning("[COMPOUND] No se pudo obtener balance: {Error}", balanceResult.Error?.Message);
            }
        }
        catch
        {
            availableBalance = 0;
        }

        // Calcular earnings sobre lo ya compuesto
        if (_totalCompounded > 0)
        {
            var apy = apyRates.GetValueOrDefault(asset, 2.0m);
            var checkIntervalMin = int.Parse(_config["AutoCompound:CheckIntervalMinutes"] ?? "60");
            var periodsPerYear = 525600m / checkIntervalMin;
            var ratePerPeriod = apy / 100 / periodsPerYear;
            var periodEarning = _totalCompounded * ratePerPeriod;
            _estimatedEarnings += periodEarning;

            _logger.LogInformation("[COMPOUND] Earning este periodo: ${Earn:F6} | APY: {APY}% | Total earnings: ${Total:F4}",
                periodEarning, apy, _estimatedEarnings);
        }

        if (availableBalance >= threshold)
        {
            var toCompound = Math.Floor(availableBalance - threshold / 2);
            if (toCompound >= threshold)
            {
                _totalCompounded += toCompound;
                _compoundCount++;

                _logger.LogInformation("[COMPOUND] PAPER: Moviendo ${Amount:F2} a Simple Earn | Total: ${Total:F2}",
                    toCompound, _totalCompounded);

                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"\n  [COMPOUND] ${toCompound:F2} -> Simple Earn | Total: ${_totalCompounded:F2} | Est. APY earnings: ${_estimatedEarnings:F4}");
                Console.ResetColor();

                _notifications.SendAlert("Auto-Compound",
                    $"${toCompound:F2} movido a Earn | Total: ${_totalCompounded:F2}");
            }
        }
        else
        {
            _logger.LogInformation("[COMPOUND] Balance ${Bal:F2} < threshold ${Thr:F2} - sin accion",
                availableBalance, threshold);
        }
    }

    private async Task RunLiveCheck(string asset, decimal threshold)
    {
        var balanceResult = await _client.UsdFuturesApi.Account.GetBalancesAsync();
        if (!balanceResult.Success)
        {
            _logger.LogError("[COMPOUND] Error obteniendo balance: {Error}", balanceResult.Error?.Message);
            return;
        }

        var usdtBalance = balanceResult.Data.FirstOrDefault(b => b.Asset == "USDT");
        var availableBalance = usdtBalance?.AvailableBalance ?? 0;
        _logger.LogInformation("[COMPOUND] Balance futuros disponible: ${Bal:F2}", availableBalance);

        if (availableBalance < threshold)
        {
            _logger.LogInformation("[COMPOUND] ${Bal:F2} < ${Thr:F2} threshold - sin accion",
                availableBalance, threshold);
            return;
        }

        var transferAmount = Math.Floor(availableBalance - threshold / 2);
        if (transferAmount < threshold) return;

        var transferResult = await _client.GeneralApi.Futures
            .TransferFuturesAccountAsync(asset, transferAmount,
                Binance.Net.Enums.FuturesTransferType.FromUsdtFuturesToSpot);

        if (!transferResult.Success)
        {
            _logger.LogError("[COMPOUND] Error en transfer: {Error}", transferResult.Error?.Message);
            return;
        }

        _logger.LogInformation("[COMPOUND] Transferido ${Amount:F2} de Futuros a Spot", transferAmount);

        try
        {
            var earnResult = await _client.GeneralApi.SimpleEarn
                .SubscribeFlexibleProductAsync("USDT001", transferAmount);

            if (earnResult.Success)
            {
                _totalCompounded += transferAmount;
                _compoundCount++;

                _logger.LogInformation("[COMPOUND] LIVE: ${Amount:F2} suscrito a Simple Earn | Total: ${Total:F2}",
                    transferAmount, _totalCompounded);

                _notifications.SendTradeNotification("Auto-Compound",
                    $"${transferAmount:F2} -> Simple Earn\nTotal: ${_totalCompounded:F2}",
                    true);
            }
            else
            {
                _logger.LogError("[COMPOUND] Error en Simple Earn: {Error}", earnResult.Error?.Message);
                await _client.GeneralApi.Futures
                    .TransferFuturesAccountAsync(asset, transferAmount,
                        Binance.Net.Enums.FuturesTransferType.FromSpotToUsdtFutures);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[COMPOUND] Error suscribiendo a Earn");
        }
    }
}
