using Futuros.Bot.Models;

namespace Futuros.Bot.Strategies;

/// <summary>
/// Confirma entradas 1h con velas 4h totalmente cerradas y analogías históricas.
/// La agregación excluye el bloque 4h incompleto para evitar look-ahead.
/// </summary>
public sealed class FourHourConfirmationStrategy : IStrategy
{
    private const int HoursPerCandle = 4;
    private readonly IStrategy _inner;
    private readonly decimal _minimumDirectionalProbability;
    private readonly decimal _minimumExpectedReturnPercent;
    private readonly decimal _minimumAdx;
    private readonly bool _requireAlignedRegime;

    public FourHourConfirmationStrategy(
        IStrategy inner,
        decimal minimumDirectionalProbability = 0.45m,
        decimal minimumExpectedReturnPercent = -0.10m,
        decimal minimumAdx = 15m,
        bool requireAlignedRegime = false)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        if (minimumDirectionalProbability is < 0.40m or >= 1m)
            throw new ArgumentOutOfRangeException(nameof(minimumDirectionalProbability));
        if (minimumAdx < 0) throw new ArgumentOutOfRangeException(nameof(minimumAdx));

        _minimumDirectionalProbability = minimumDirectionalProbability;
        _minimumExpectedReturnPercent = minimumExpectedReturnPercent;
        _minimumAdx = minimumAdx;
        _requireAlignedRegime = requireAlignedRegime;
    }

    public string Name => $"{_inner.Name} + Confirmación 4h V2";
    public string Description =>
        $"{_inner.Description}; {(_requireAlignedRegime ? "confirmación" : "veto adverso")} " +
        "con régimen/analogías 4h cerradas";

    public TradeSignal Evaluate(IReadOnlyList<CandleData> candles, SignalType? currentPosition)
    {
        var innerSignal = _inner.Evaluate(candles, currentPosition);
        if (innerSignal.Signal is SignalType.None or SignalType.CloseLong or SignalType.CloseShort)
            return innerSignal;

        var higherTimeframe = AggregateClosedCandles(candles);
        var reading = CandleMarketAnalyzer.Analyze(higherTimeframe, horizonCandles: 3, neighbors: 40);
        if (!reading.HasForecast || reading.IsOverextended || reading.Adx < _minimumAdx)
            return NoSignal();

        var bearishProbability = 1m - reading.BullishProbability;
        var longAllowed = innerSignal.Signal == SignalType.Long &&
            RegimeAllowed(reading.Regime, SignalType.Long) &&
            reading.BullishProbability >= _minimumDirectionalProbability &&
            reading.ExpectedReturnPercent >= _minimumExpectedReturnPercent &&
            reading.Pattern is not ("Envolvente bajista" or "Rechazo superior (estrella fugaz)");
        var shortAllowed = innerSignal.Signal == SignalType.Short &&
            RegimeAllowed(reading.Regime, SignalType.Short) &&
            bearishProbability >= _minimumDirectionalProbability &&
            reading.ExpectedReturnPercent <= -_minimumExpectedReturnPercent &&
            reading.Pattern is not ("Envolvente alcista" or "Rechazo inferior (martillo)");
        if (!longAllowed && !shortAllowed)
            return NoSignal();

        var probability = innerSignal.Signal == SignalType.Long
            ? reading.BullishProbability
            : bearishProbability;
        return innerSignal with
        {
            StrategyName = Name,
            Confidence = Math.Min(innerSignal.Confidence, probability),
            Reason = $"{innerSignal.Reason} | 4h {reading.Regime}, ADX {reading.Adx:F1}, " +
                     $"Pdir {probability:P1}, E[12h] {reading.ExpectedReturnPercent:F3}%"
        };
    }

    private bool RegimeAllowed(MarketRegime regime, SignalType direction) => direction switch
    {
        SignalType.Long when _requireAlignedRegime => regime == MarketRegime.BullishTrend,
        SignalType.Short when _requireAlignedRegime => regime == MarketRegime.BearishTrend,
        SignalType.Long => regime != MarketRegime.BearishTrend,
        SignalType.Short => regime != MarketRegime.BullishTrend,
        _ => false
    };

    internal static IReadOnlyList<CandleData> AggregateClosedCandles(
        IReadOnlyList<CandleData> candles)
    {
        return candles
            .OrderBy(c => c.OpenTime)
            .GroupBy(c => FourHourBucket(c.OpenTime))
            .Select(group => group
                .GroupBy(c => c.OpenTime)
                .Select(duplicates => duplicates.Last())
                .OrderBy(c => c.OpenTime)
                .ToList())
            .Where(IsCompleteBucket)
            .Select(group => new CandleData
            {
                OpenTime = FourHourBucket(group[0].OpenTime),
                Open = group[0].Open,
                High = group.Max(c => c.High),
                Low = group.Min(c => c.Low),
                Close = group[^1].Close,
                Volume = group.Sum(c => c.Volume)
            })
            .ToList();
    }

    private static bool IsCompleteBucket(IReadOnlyList<CandleData> group)
    {
        if (group.Count != HoursPerCandle)
            return false;

        var bucket = FourHourBucket(group[0].OpenTime);
        for (var hour = 0; hour < HoursPerCandle; hour++)
        {
            if (group[hour].OpenTime != bucket.AddHours(hour))
                return false;
        }

        return true;
    }

    private static DateTime FourHourBucket(DateTime time)
    {
        var utc = time.Kind == DateTimeKind.Utc
            ? time
            : DateTime.SpecifyKind(time, DateTimeKind.Utc);
        return new DateTime(
            utc.Year,
            utc.Month,
            utc.Day,
            utc.Hour - utc.Hour % HoursPerCandle,
            0,
            0,
            DateTimeKind.Utc);
    }

    private static TradeSignal NoSignal() => new() { Signal = SignalType.None };
}
