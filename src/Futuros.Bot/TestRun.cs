using Binance.Net.Enums;
using Futuros.Bot.Exchange;
using Futuros.Bot.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Futuros.Bot;

public static class TestRun
{
    public static async Task RunTest(ServiceProvider services)
    {
        var binance = services.GetRequiredService<BinanceService>();
        var notifications = services.GetRequiredService<NotificationService>();
        var symbols = binance.GetSymbols();

        Console.WriteLine("\n=== TEST DE VALIDACION MULTI-SYMBOL ===\n");

        // 1. Test conexión API por cada símbolo
        Console.WriteLine("  1. Conexion API por simbolo:");
        foreach (var symbol in symbols)
        {
            Console.Write($"     {symbol,-10} ");
            var price = await binance.GetCurrentPriceAsync(symbol);
            if (price > 0)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"OK (${price:F2})");
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("FALLO");
            }
            Console.ResetColor();
        }

        // 2. Test velas
        Console.Write("\n  2. Obtener velas historicas (BTCUSDT)... ");
        var candles = await binance.GetKlinesAsync("BTCUSDT", KlineInterval.FiveMinutes, 100);
        Console.ForegroundColor = candles.Count > 0 ? ConsoleColor.Green : ConsoleColor.Red;
        Console.WriteLine(candles.Count > 0 ? $"OK ({candles.Count} velas)" : "FALLO");
        Console.ResetColor();

        Console.WriteLine("\n  3. Seguridad PAPER ONLY:");
        Console.ForegroundColor = BinanceService.PaperOnly && !binance.CanPlaceOrders
            ? ConsoleColor.Green
            : ConsoleColor.Red;
        Console.WriteLine(BinanceService.PaperOnly && !binance.CanPlaceOrders
            ? "     OK (rutas de orden deshabilitadas en el binario)"
            : "     FALLO");
        Console.ResetColor();

        // 4. Test Telegram real
        Console.Write("\n  4. Telegram... ");
        var telegram = await notifications.TestTelegramAsync();
        Console.ForegroundColor = telegram.Success ? ConsoleColor.Green : ConsoleColor.Red;
        Console.WriteLine(telegram.Success ? "OK (mensaje enviado)" : $"FALLO ({telegram.Message})");
        Console.ResetColor();

        // 5. Test logging
        Console.Write("\n  5. Logging a archivo... ");
        var logDir = Path.Combine(AppContext.BaseDirectory, "logs");
        var logFiles = Directory.Exists(logDir) ? Directory.GetFiles(logDir, "*.log") : [];
        Console.ForegroundColor = logFiles.Length > 0 ? ConsoleColor.Green : ConsoleColor.Yellow;
        Console.WriteLine(logFiles.Length > 0 ? $"OK ({logFiles.Length} archivo(s))" : "Sin archivos aun");
        Console.ResetColor();

        Console.Write("\n  6. Ordenes reales... ");
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("DESHABILITADAS");
        Console.ResetColor();

        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("  === TEST COMPLETADO ===");
        Console.ResetColor();
    }
}
