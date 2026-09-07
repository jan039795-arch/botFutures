using Futuros.Bot.Models;

namespace Futuros.Bot.Strategies;

/// <summary>
/// Estrategia explícita de abstención. Permite mantener un símbolo bajo
/// observación sin abrir operaciones cuando no supera el filtro de validación.
/// </summary>
public sealed class NoTradeStrategy(string reason = "Sin ventaja validada") : IStrategy
{
    public string Name => "OBSERVE ONLY";
    public string Description => reason;

    public TradeSignal Evaluate(IReadOnlyList<CandleData> candles, SignalType? currentPosition) =>
        new() { Signal = SignalType.None };
}
