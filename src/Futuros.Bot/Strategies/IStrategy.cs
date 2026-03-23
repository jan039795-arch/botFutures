using Futuros.Bot.Models;

namespace Futuros.Bot.Strategies;

public interface IStrategy
{
    string Name { get; }
    string Description { get; }
    TradeSignal Evaluate(IReadOnlyList<CandleData> candles, SignalType? currentPosition);
}
