using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Services;

/// <summary>
/// Simulador paper de auto-compound. No contiene cliente autenticado ni rutas para
/// transferir fondos o suscribirse a productos reales.
/// </summary>
public sealed class AutoCompoundService
{
    private readonly ILogger<AutoCompoundService> _logger;
    private readonly IConfiguration _config;
    private readonly NotificationService _notifications;
    private decimal _totalCompounded;
    private decimal _estimatedEarnings;
    private decimal _paperAvailableBalance;
    private int _compoundCount;

    public AutoCompoundService(
        IConfiguration config,
        NotificationService notifications,
        ILogger<AutoCompoundService> logger)
    {
        _config = config;
        _notifications = notifications;
        _logger = logger;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        if (!bool.Parse(_config["PaperTrading:Enabled"] ?? "true"))
            _logger.LogWarning("PaperTrading:Enabled=false ignorado: Auto-Compound es PAPER ONLY.");

        var threshold = decimal.Parse(_config["AutoCompound:Threshold"] ?? "50");
        var checkIntervalMin = int.Parse(_config["AutoCompound:CheckIntervalMinutes"] ?? "60");
        var targetAsset = _config["AutoCompound:TargetAsset"] ?? "USDT";
        _paperAvailableBalance = decimal.Parse(_config["AutoCompound:PaperAvailableBalance"] ?? "0");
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
        Console.WriteLine("\n  ╔══════════════════════════════════════════════╗");
        Console.WriteLine("  ║       AUTO-COMPOUND SIMULADO [PAPER]         ║");
        Console.WriteLine("  ╚══════════════════════════════════════════════╝");
        Console.ResetColor();
        Console.WriteLine($"  Asset:     {targetAsset}");
        Console.WriteLine($"  Disponible virtual: ${_paperAvailableBalance:F2}");
        Console.WriteLine($"  Threshold: ${threshold:F2}");
        Console.WriteLine($"  Check:     cada {checkIntervalMin} min");
        Console.WriteLine($"  APY sim:   {apyRates.GetValueOrDefault(targetAsset, 2.0m)}%\n");

        _logger.LogInformation(
            "=== Auto-Compound PAPER iniciado === Target: {Asset} | Disponible: ${Balance:F2}",
            targetAsset,
            _paperAvailableBalance);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                RunPaperCheck(targetAsset, threshold, checkIntervalMin, apyRates);
                var nextCheck = DateTime.Now.AddMinutes(checkIntervalMin);
                Console.Write(
                    $"\r  COMPOUND PAPER | Disponible: ${_paperAvailableBalance:F2} | " +
                    $"Compuesto: ${_totalCompounded:F2} | Earnings: ${_estimatedEarnings:F4} | " +
                    $"Next: {nextCheck:HH:mm}  ");
                await Task.Delay(TimeSpan.FromMinutes(checkIntervalMin), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[COMPOUND PAPER] Error");
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
        }

        Console.WriteLine();
        _notifications.SendAlert(
            "Auto-Compound PAPER detenido",
            $"Compuesto virtual: ${_totalCompounded:F2} | Earnings: ${_estimatedEarnings:F4}");
    }

    private void RunPaperCheck(
        string asset,
        decimal threshold,
        int checkIntervalMin,
        IReadOnlyDictionary<string, decimal> apyRates)
    {
        if (_totalCompounded > 0)
        {
            var apy = apyRates.GetValueOrDefault(asset, 2.0m);
            var periodsPerYear = 525_600m / Math.Max(1, checkIntervalMin);
            _estimatedEarnings += _totalCompounded * (apy / 100m / periodsPerYear);
        }

        if (_paperAvailableBalance < threshold)
            return;

        var amount = Math.Floor(_paperAvailableBalance - threshold / 2m);
        if (amount < threshold)
            return;

        _paperAvailableBalance -= amount;
        _totalCompounded += amount;
        _compoundCount++;
        _logger.LogInformation(
            "[COMPOUND PAPER] ${Amount:F2} movidos virtualmente a Earn | Total: ${Total:F2}",
            amount,
            _totalCompounded);
        _notifications.SendAlert(
            "Auto-Compound PAPER",
            $"${amount:F2} simulados en Earn | Total virtual: ${_totalCompounded:F2}");
    }
}
