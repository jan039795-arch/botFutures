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

        // 3. Test leverage por símbolo
        Console.WriteLine("\n  3. Configurar leverage 20x:");
        foreach (var symbol in symbols)
        {
            Console.Write($"     {symbol,-10} ");
            var ok = await binance.SetLeverageAsync(symbol);
            Console.ForegroundColor = ok ? ConsoleColor.Green : ConsoleColor.Red;
            Console.WriteLine(ok ? "OK" : "FALLO");
            Console.ResetColor();
        }

        // 4. Test notificación
        Console.Write("\n  4. Notificacion Windows Toast... ");
        try
        {
            notifications.SendAlert("Test Multi-Symbol",
                $"Bot conectado | {symbols.Count} pares activos");
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("OK (revisa tu pantalla)");
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"FALLO ({ex.Message})");
        }
        Console.ResetColor();

        // 5. Test logging
        Console.Write("\n  5. Logging a archivo... ");
        var logDir = Path.Combine(AppContext.BaseDirectory, "logs");
        var logFiles = Directory.Exists(logDir) ? Directory.GetFiles(logDir, "*.log") : [];
        Console.ForegroundColor = logFiles.Length > 0 ? ConsoleColor.Green : ConsoleColor.Yellow;
        Console.WriteLine(logFiles.Length > 0 ? $"OK ({logFiles.Length} archivo(s))" : "Sin archivos aun");
        Console.ResetColor();

        // 6. Test orden BTCUSDT
        Console.Write("\n  6. Orden prueba (BUY BTCUSDT + cierre)... ");
        var buyOk = await binance.PlaceMarketOrderAsync("BTCUSDT", OrderSide.Buy);
        if (buyOk)
        {
            await Task.Delay(1000);
            var closeOk = await binance.ClosePositionAsync("BTCUSDT");
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"OK (compra: OK, cierre: {(closeOk ? "OK" : "FALLO")})");
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("FALLO");
        }
        Console.ResetColor();

        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("  === TEST COMPLETADO ===");
        Console.ResetColor();
    }
}
