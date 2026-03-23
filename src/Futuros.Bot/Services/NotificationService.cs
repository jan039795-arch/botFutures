using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Services;

public class NotificationService
{
    private readonly ILogger<NotificationService>? _logger;
    private static readonly bool IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    public NotificationService() { }

    public NotificationService(ILogger<NotificationService> logger)
    {
        _logger = logger;
    }

    public void SendTradeNotification(string title, string message, bool isProfit)
    {
        _logger?.LogInformation("[NOTIF] {Title} | {Message}", title, message);
        if (IsWindows) ShowWindowsToast($"Futuros Bot - {title}", message);
    }

    public void SendSignalNotification(string strategy, string signal, string reason, decimal price)
    {
        _logger?.LogInformation("[SIGNAL] {Signal} | {Strategy} | ${Price:F2} | {Reason}", signal, strategy, price, reason);
        if (IsWindows) ShowWindowsToast($"Señal: {signal}", $"{strategy} | ${price:F2}\n{reason}");
    }

    public void SendAlert(string title, string message)
    {
        _logger?.LogInformation("[ALERT] {Title} | {Message}", title, message);
        if (IsWindows) ShowWindowsToast(title, message);
    }

    private static void ShowWindowsToast(string title, string message)
    {
        try
        {
            // Usa reflection para no fallar en Linux donde el assembly no existe
            var type = Type.GetType("Microsoft.Toolkit.Uwp.Notifications.ToastContentBuilder, Microsoft.Toolkit.Uwp.Notifications");
            if (type == null) return;

            var builder = Activator.CreateInstance(type);
            var addText = type.GetMethod("AddText", new[] { typeof(string) });
            var show = type.GetMethod("Show", Type.EmptyTypes);

            if (builder != null && addText != null && show != null)
            {
                addText.Invoke(builder, new object[] { title });
                addText.Invoke(builder, new object[] { message });
                show.Invoke(builder, null);
            }
        }
        catch { }
    }
}
