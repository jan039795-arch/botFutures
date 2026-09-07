using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Futuros.Bot.Services;

public sealed record TelegramTestResult(bool Success, string Message, string? BotUsername = null);

/// <summary>
/// Centraliza logs, toast de Windows y Telegram. Los avisos ordinarios se envían
/// mediante una cola para que una caída de Telegram nunca bloquee el loop de mercado.
/// </summary>
public sealed class NotificationService : IAsyncDisposable
{
    private static readonly bool IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
    private readonly ILogger<NotificationService> _logger;
    private readonly HttpClient _httpClient;
    private readonly Channel<string> _telegramQueue;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _telegramWorker;
    private readonly string _botToken;
    private readonly string _chatId;
    private int _missingConfigurationLogged;

    public bool TelegramEnabled { get; }
    public bool TelegramRequired { get; }
    public bool IsTelegramConfigured =>
        TelegramEnabled &&
        !string.IsNullOrWhiteSpace(_botToken) &&
        !string.IsNullOrWhiteSpace(_chatId);

    public NotificationService(IConfiguration config, ILogger<NotificationService> logger)
    {
        _logger = logger;
        var botToken = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN") ??
                       config["Telegram:BotToken"] ?? string.Empty;
        var chatId = Environment.GetEnvironmentVariable("TELEGRAM_CHAT_ID") ??
                     config["Telegram:ChatId"] ?? string.Empty;
        var credentialsFile = config["Telegram:CredentialsFile"];
        if ((string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId)) &&
            !string.IsNullOrWhiteSpace(credentialsFile))
        {
            try
            {
                var expandedPath = Environment.ExpandEnvironmentVariables(credentialsFile);
                var fullPath = Path.IsPathRooted(expandedPath)
                    ? expandedPath
                    : Path.GetFullPath(expandedPath, Directory.GetCurrentDirectory());
                var imported = LoadTelegramCredentials(fullPath);
                botToken = string.IsNullOrWhiteSpace(botToken) ? imported.BotToken : botToken;
                chatId = string.IsNullOrWhiteSpace(chatId) ? imported.ChatId : chatId;
                _logger.LogInformation("[TELEGRAM] Credenciales cargadas desde archivo local configurado.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "[TELEGRAM] No se pudo leer CredentialsFile ({ExceptionType}).",
                    ex.GetType().Name);
            }
        }

        _botToken = botToken;
        _chatId = chatId;
        TelegramEnabled = bool.TryParse(config["Telegram:Enabled"], out var enabled) ? enabled : true;
        TelegramRequired = bool.TryParse(config["Telegram:Required"], out var required) ? required : true;

        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        _telegramQueue = Channel.CreateBounded<string>(new BoundedChannelOptions(100)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _telegramWorker = ProcessTelegramQueueAsync(_shutdown.Token);
    }

    public void SendTradeNotification(string title, string message, bool isProfit)
    {
        _logger.LogInformation("[NOTIF] {Title} | {Message}", title, message);
        if (IsWindows) ShowWindowsToast($"Futuros Bot - {title}", message);
        QueueTelegram($"{(isProfit ? "✅" : "🔻")} {title}\n{message}");
    }

    public void SendSignalNotification(string strategy, string signal, string reason, decimal price)
    {
        _logger.LogInformation(
            "[SIGNAL] {Signal} | {Strategy} | ${Price:F2} | {Reason}",
            signal,
            strategy,
            price,
            reason);
        if (IsWindows) ShowWindowsToast($"Señal: {signal}", $"{strategy} | ${price:F2}\n{reason}");
        QueueTelegram($"📊 {signal}\n{strategy}\nPrecio: ${price:F2}\n{reason}");
    }

    public void SendAlert(string title, string message)
    {
        _logger.LogInformation("[ALERT] {Title} | {Message}", title, message);
        if (IsWindows) ShowWindowsToast(title, message);
        QueueTelegram($"🔔 {title}\n{message}");
    }

    /// <summary>
    /// Valida token con getMe y confirma el chat enviando un mensaje real de prueba.
    /// Nunca incluye el token o chat id en logs ni en el resultado.
    /// </summary>
    public async Task<TelegramTestResult> TestTelegramAsync(CancellationToken cancellationToken = default)
    {
        if (!TelegramEnabled)
            return new TelegramTestResult(false, "Telegram está deshabilitado en configuración.");
        if (!IsTelegramConfigured)
            return new TelegramTestResult(
                false,
                "Faltan TELEGRAM_BOT_TOKEN y/o TELEGRAM_CHAT_ID.");

        try
        {
            using var response = await _httpClient.GetAsync(
                BuildTelegramUrl("getMe"),
                cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new TelegramTestResult(false, $"Telegram getMe respondió HTTP {(int)response.StatusCode}.");

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
                return new TelegramTestResult(false, "Telegram rechazó el token configurado.");

            string? username = null;
            if (document.RootElement.TryGetProperty("result", out var result) &&
                result.TryGetProperty("username", out var usernameElement))
                username = usernameElement.GetString();

            var sent = await SendTelegramDirectAsync(
                "✅ Futuros Bot 2.0\nTelegram conectado correctamente.\nModo: PAPER ONLY",
                cancellationToken);
            return sent
                ? new TelegramTestResult(true, "Token y chat verificados; mensaje de prueba enviado.", username)
                : new TelegramTestResult(false, "Token válido, pero no se pudo enviar al chat configurado.", username);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new TelegramTestResult(false, "Telegram no respondió antes del timeout.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[TELEGRAM] Prueba falló ({ExceptionType})", ex.GetType().Name);
            return new TelegramTestResult(false, $"Error de conexión con Telegram ({ex.GetType().Name}).");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _telegramQueue.Writer.TryComplete();
        try
        {
            await _telegramWorker.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            _shutdown.Cancel();
        }
        finally
        {
            _shutdown.Dispose();
            _httpClient.Dispose();
        }
    }

    private void QueueTelegram(string message)
    {
        if (!TelegramEnabled) return;
        if (!IsTelegramConfigured)
        {
            if (Interlocked.Exchange(ref _missingConfigurationLogged, 1) == 0)
                _logger.LogWarning(
                    "[TELEGRAM] No configurado. Define TELEGRAM_BOT_TOKEN y TELEGRAM_CHAT_ID.");
            return;
        }

        if (!_telegramQueue.Writer.TryWrite(Truncate(message)))
            _logger.LogWarning("[TELEGRAM] Cola llena; aviso descartado.");
    }

    private async Task ProcessTelegramQueueAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var message in _telegramQueue.Reader.ReadAllAsync(cancellationToken))
            {
                var sent = await SendTelegramDirectAsync(message, cancellationToken);
                if (!sent)
                    _logger.LogWarning("[TELEGRAM] No se pudo entregar un aviso después de reintentos.");
            }
        }
        catch (OperationCanceledException)
        {
            // Cierre normal del proceso.
        }
    }

    private async Task<bool> SendTelegramDirectAsync(string message, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                var json = JsonSerializer.Serialize(new
                {
                    chat_id = _chatId,
                    text = Truncate(message),
                    disable_web_page_preview = true
                });
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = await _httpClient.PostAsync(
                    BuildTelegramUrl("sendMessage"),
                    content,
                    cancellationToken);

                if (response.IsSuccessStatusCode)
                    return true;

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
                {
                    _logger.LogWarning(
                        "[TELEGRAM] Envío rechazado con HTTP {StatusCode}; no se reintentará.",
                        (int)response.StatusCode);
                    return false;
                }

                if (attempt < 3)
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "[TELEGRAM] Intento {Attempt}/3 falló ({ExceptionType})",
                    attempt,
                    ex.GetType().Name);
                if (attempt < 3)
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken);
            }
        }

        return false;
    }

    private string BuildTelegramUrl(string method) =>
        $"https://api.telegram.org/bot{_botToken}/{method}";

    private static (string BotToken, string ChatId) LoadTelegramCredentials(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (!document.RootElement.TryGetProperty("Telegram", out var telegram))
            return (string.Empty, string.Empty);

        var token = telegram.TryGetProperty("BotToken", out var tokenElement)
            ? tokenElement.GetString() ?? string.Empty
            : string.Empty;
        var chat = telegram.TryGetProperty("ChatId", out var chatElement)
            ? chatElement.GetString() ?? string.Empty
            : string.Empty;
        return (token, chat);
    }

    private static string Truncate(string message) =>
        message.Length <= 4_000 ? message : message[..4_000];

    private static void ShowWindowsToast(string title, string message)
    {
        try
        {
            var type = Type.GetType(
                "Microsoft.Toolkit.Uwp.Notifications.ToastContentBuilder, Microsoft.Toolkit.Uwp.Notifications");
            if (type == null) return;

            var builder = Activator.CreateInstance(type);
            var addText = type.GetMethod("AddText", [typeof(string)]);
            var show = type.GetMethod("Show", Type.EmptyTypes);

            if (builder != null && addText != null && show != null)
            {
                addText.Invoke(builder, [title]);
                addText.Invoke(builder, [message]);
                show.Invoke(builder, null);
            }
        }
        catch
        {
            // Una notificación de escritorio nunca debe detener el bot.
        }
    }
}
