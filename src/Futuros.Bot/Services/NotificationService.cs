using Microsoft.Toolkit.Uwp.Notifications;

namespace Futuros.Bot.Services;

public class NotificationService
{
    public void SendTradeNotification(string title, string message, bool isProfit)
    {
        try
        {
            new ToastContentBuilder()
                .AddArgument("action", "viewTrade")
                .AddText($"🤖 Futuros Bot - {title}")
                .AddText(message)
                .AddAttributionText(isProfit ? "✅ Ganancia" : "❌ Pérdida")
                .Show();
        }
        catch
        {
            // Silenciar si no hay soporte de notificaciones
        }
    }

    public void SendSignalNotification(string strategy, string signal, string reason, decimal price)
    {
        try
        {
            new ToastContentBuilder()
                .AddArgument("action", "viewSignal")
                .AddText($"📊 Señal: {signal}")
                .AddText($"{strategy} | ${price:F2}")
                .AddText(reason)
                .Show();
        }
        catch { }
    }

    public void SendAlert(string title, string message)
    {
        try
        {
            new ToastContentBuilder()
                .AddArgument("action", "viewAlert")
                .AddText($"⚠️ {title}")
                .AddText(message)
                .Show();
        }
        catch { }
    }
}
