using Futuros.Bot.Models;
using Skender.Stock.Indicators;

namespace Futuros.Bot.Strategies;

/// <summary>
/// Confirma las entradas de otra estrategia con fuerza ADX y dirección DI.
/// No crea señales ni altera las salidas de la estrategia envuelta.
/// </summary>
public sealed class DirectionalStrengthGateStrategy : IStrategy
{
    private readonly IStrategy _inner;
    private readonly decimal _minimumAdx;
    private readonly decimal _minimumDiRatio;
    private readonly decimal _maximumAdxDeclineFactor;

    public DirectionalStrengthGateStrategy(
        IStrategy inner,
        decimal minimumAdx,
        decimal minimumDiRatio = 1.05m,
        decimal maximumAdxDeclineFactor = 0.95m)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        if (minimumAdx <= 0) throw new ArgumentOutOfRangeException(nameof(minimumAdx));
        if (minimumDiRatio < 1m) throw new ArgumentOutOfRangeException(nameof(minimumDiRatio));
        if (maximumAdxDeclineFactor is <= 0m or > 1m)
            throw new ArgumentOutOfRangeException(nameof(maximumAdxDeclineFactor));

        _minimumAdx = minimumAdx;
        _minimumDiRatio = minimumDiRatio;
        _maximumAdxDeclineFactor = maximumAdxDeclineFactor;
    }

    public string Name => $"{_inner.Name} + ADX/DI V2";
    public string Description =>
        $"{_inner.Description}; entrada con ADX>={_minimumAdx:0.#}, DI alineado y ADX estable";

    public TradeSignal Evaluate(IReadOnlyList<CandleData> candles, SignalType? currentPosition)
    {
        var innerSignal = _inner.Evaluate(candles, currentPosition);
        if (innerSignal.Signal is SignalType.None or SignalType.CloseLong or SignalType.CloseShort)
            return innerSignal;
        if (candles.Count < 30)
            return NoSignal();

        var adx = candles.Select(c => c.ToQuote()).GetAdx(14).ToList();
        var current = adx[^1];
        var previous = adx[^2];
        var adxNow = (decimal?)current.Adx;
        var adxPrevious = (decimal?)previous.Adx;
        var positiveDi = (decimal?)current.Pdi;
        var negativeDi = (decimal?)current.Mdi;
        if (adxNow is null || adxPrevious is null || positiveDi is null || negativeDi is null)
            return NoSignal();

        var strengthAllowed = adxNow >= _minimumAdx &&
            adxNow >= adxPrevious * _maximumAdxDeclineFactor;
        var directionAllowed = innerSignal.Signal == SignalType.Long
            ? positiveDi >= negativeDi * _minimumDiRatio
            : negativeDi >= positiveDi * _minimumDiRatio;
        if (!strengthAllowed || !directionAllowed)
            return NoSignal();

        return innerSignal with
        {
            StrategyName = Name,
            Confidence = Math.Min(0.90m, innerSignal.Confidence + 0.03m),
            Reason = $"{innerSignal.Reason} | ADX {adxNow:F1} (prev {adxPrevious:F1}), " +
                     $"+DI {positiveDi:F1}/-DI {negativeDi:F1}"
        };
    }

    private static TradeSignal NoSignal() => new() { Signal = SignalType.None };
}
