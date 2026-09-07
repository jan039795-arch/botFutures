using Futuros.Bot.Models;
using Skender.Stock.Indicators;

namespace Futuros.Bot.Strategies;

public enum MarketRegime
{
    Neutral,
    BullishTrend,
    BearishTrend
}

/// <summary>
/// Lectura cuantitativa de la última vela y pronóstico por analogías históricas.
/// El objetivo no es asignar poderes predictivos a una figura aislada, sino medir
/// el contexto completo y expresar la incertidumbre de forma explícita.
/// </summary>
public sealed record CandleMarketReading
{
    public DateTime Timestamp { get; init; }
    public MarketRegime Regime { get; init; }
    public string Pattern { get; init; } = "Sin figura dominante";
    public decimal Adx { get; init; }
    public decimal AtrPercent { get; init; }
    public decimal RelativeVolume { get; init; }
    public decimal BodyRangeRatio { get; init; }
    public decimal CloseLocation { get; init; }
    public decimal DistanceFromEma20Atr { get; init; }
    public decimal BullishProbability { get; init; } = 0.5m;
    public decimal ExpectedReturnPercent { get; init; }
    public decimal MedianReturnPercent { get; init; }
    public decimal AverageAnalogDistance { get; init; }
    public decimal Confidence { get; init; }
    public int AnalogCount { get; init; }
    public int HorizonCandles { get; init; }
    public bool HasForecast { get; init; }
    public bool IsOverextended => Math.Abs(DistanceFromEma20Atr) > 2m;
}

public static class CandleMarketAnalyzer
{
    private const int MinimumIndicatorCandles = 210;

    public static CandleMarketReading Analyze(
        IReadOnlyList<CandleData> candles,
        int horizonCandles = 12,
        int neighbors = 40)
    {
        ArgumentNullException.ThrowIfNull(candles);
        if (horizonCandles < 1) throw new ArgumentOutOfRangeException(nameof(horizonCandles));
        if (neighbors < 10) throw new ArgumentOutOfRangeException(nameof(neighbors));

        var ordered = candles
            .Where(IsValid)
            .GroupBy(c => c.OpenTime)
            .Select(g => g.Last())
            .OrderBy(c => c.OpenTime)
            .ToList();

        if (ordered.Count < MinimumIndicatorCandles)
            return EmptyReading(ordered, horizonCandles);

        var quotes = ordered.Select(c => c.ToQuote()).ToList();
        var ema20 = quotes.GetEma(20).ToList();
        var ema50 = quotes.GetEma(50).ToList();
        var ema200 = quotes.GetEma(200).ToList();
        var rsi = quotes.GetRsi(14).ToList();
        var atr = quotes.GetAtr(14).ToList();
        var adx = quotes.GetAdx(14).ToList();

        var points = new List<FeaturePoint>();
        for (var i = 200; i < ordered.Count; i++)
        {
            var point = BuildFeaturePoint(ordered, i, ema20, ema50, ema200, rsi, atr, adx);
            if (point is not null)
                points.Add(point);
        }

        var current = points.LastOrDefault(p => p.Index == ordered.Count - 1);
        if (current is null)
            return EmptyReading(ordered, horizonCandles);

        var candidates = points
            .Where(p => p.Index + horizonCandles < ordered.Count - 1)
            .Select(p => new Analog(
                Distance(current.Features, p.Features),
                ReturnPercent(ordered[p.Index].Close, ordered[p.Index + horizonCandles].Close)))
            .OrderBy(a => a.Distance)
            .Take(neighbors)
            .ToList();

        var pattern = DetectPattern(ordered, ordered.Count - 1);
        var regime = DetectRegime(current);
        var reading = new CandleMarketReading
        {
            Timestamp = ordered[^1].OpenTime,
            Regime = regime,
            Pattern = pattern,
            Adx = current.Adx,
            AtrPercent = current.AtrPercent,
            RelativeVolume = current.RelativeVolume,
            BodyRangeRatio = current.BodyRangeRatio,
            CloseLocation = current.CloseLocation,
            DistanceFromEma20Atr = current.DistanceFromEma20Atr,
            HorizonCandles = horizonCandles,
            AnalogCount = candidates.Count
        };

        if (candidates.Count < Math.Min(20, neighbors))
            return reading;

        // La distancia nunca puede producir peso infinito y los vecinos menos
        // parecidos aportan progresivamente menos al pronóstico.
        var weighted = candidates.Select(a => new
        {
            Analog = a,
            Weight = 1m / (0.05m + a.Distance)
        }).ToList();
        var totalWeight = weighted.Sum(x => x.Weight);
        var bullishProbability = weighted
            .Where(x => x.Analog.ForwardReturnPercent > 0)
            .Sum(x => x.Weight) / totalWeight;
        var expectedReturn = weighted.Sum(x => x.Analog.ForwardReturnPercent * x.Weight) / totalWeight;
        var medianReturn = Median(candidates.Select(a => a.ForwardReturnPercent));
        var averageDistance = candidates.Average(a => a.Distance);
        var directionalCertainty = Math.Abs(bullishProbability - 0.5m) * 2m;
        var similarity = 1m / (1m + averageDistance);

        return reading with
        {
            BullishProbability = bullishProbability,
            ExpectedReturnPercent = expectedReturn,
            MedianReturnPercent = medianReturn,
            AverageAnalogDistance = averageDistance,
            Confidence = Math.Clamp(directionalCertainty * similarity, 0m, 1m),
            HasForecast = true
        };
    }

    private static FeaturePoint? BuildFeaturePoint(
        IReadOnlyList<CandleData> candles,
        int i,
        IReadOnlyList<EmaResult> ema20,
        IReadOnlyList<EmaResult> ema50,
        IReadOnlyList<EmaResult> ema200,
        IReadOnlyList<RsiResult> rsi,
        IReadOnlyList<AtrResult> atr,
        IReadOnlyList<AdxResult> adx)
    {
        var e20 = (decimal?)ema20[i].Ema;
        var e50 = (decimal?)ema50[i].Ema;
        var e200 = (decimal?)ema200[i].Ema;
        var rsiValue = (decimal?)rsi[i].Rsi;
        var atrValue = (decimal?)atr[i].Atr;
        var adxValue = (decimal?)adx[i].Adx;
        if (e20 is null || e50 is null || e200 is null || rsiValue is null ||
            atrValue is null or <= 0 || adxValue is null || candles[i].Close <= 0)
            return null;

        var candle = candles[i];
        var range = Math.Max(candle.High - candle.Low, candle.Close * 0.000001m);
        var signedBody = (candle.Close - candle.Open) / range;
        var closeLocation = (candle.Close - candle.Low) / range;
        var upperWick = (candle.High - Math.Max(candle.Open, candle.Close)) / range;
        var lowerWick = (Math.Min(candle.Open, candle.Close) - candle.Low) / range;
        var atrPercent = atrValue.Value / candle.Close * 100m;
        var avgVolume = AverageVolume(candles, i, 20);
        var relativeVolume = avgVolume > 0 ? candle.Volume / avgVolume : 1m;
        var atrScale = atrValue.Value;

        decimal NormalizedReturn(int bars)
        {
            if (i < bars || candles[i - bars].Close <= 0) return 0;
            var change = candle.Close - candles[i - bars].Close;
            return Clamp(change / atrScale, -5m, 5m) / 5m;
        }

        var features = new[]
        {
            NormalizedReturn(1),
            NormalizedReturn(3),
            NormalizedReturn(6),
            NormalizedReturn(12),
            Clamp((e20.Value - e50.Value) / atrScale, -5m, 5m) / 5m,
            Clamp((candle.Close - e200.Value) / atrScale, -10m, 10m) / 10m,
            Clamp((rsiValue.Value - 50m) / 50m, -1m, 1m),
            Clamp(adxValue.Value / 50m, 0m, 1.5m),
            Clamp(atrPercent / 5m, 0m, 2m),
            signedBody,
            closeLocation * 2m - 1m,
            upperWick,
            lowerWick,
            Clamp(relativeVolume, 0m, 3m) / 3m
        };

        return new FeaturePoint(
            i,
            features,
            e20.Value,
            e50.Value,
            e200.Value,
            adxValue.Value,
            atrPercent,
            relativeVolume,
            signedBody,
            closeLocation,
            (candle.Close - e20.Value) / atrScale);
    }

    private static MarketRegime DetectRegime(FeaturePoint point)
    {
        if (point.Ema20 > point.Ema50 && point.Ema50 > point.Ema200)
            return MarketRegime.BullishTrend;
        if (point.Ema20 < point.Ema50 && point.Ema50 < point.Ema200)
            return MarketRegime.BearishTrend;
        return MarketRegime.Neutral;
    }

    private static string DetectPattern(IReadOnlyList<CandleData> candles, int i)
    {
        var current = candles[i];
        var range = Math.Max(current.High - current.Low, current.Close * 0.000001m);
        var body = Math.Abs(current.Close - current.Open);
        var upperWick = current.High - Math.Max(current.Open, current.Close);
        var lowerWick = Math.Min(current.Open, current.Close) - current.Low;

        if (i > 0)
        {
            var previous = candles[i - 1];
            var bullishEngulfing = previous.Close < previous.Open && current.Close > current.Open &&
                current.Open <= previous.Close && current.Close >= previous.Open;
            var bearishEngulfing = previous.Close > previous.Open && current.Close < current.Open &&
                current.Open >= previous.Close && current.Close <= previous.Open;
            if (bullishEngulfing) return "Envolvente alcista";
            if (bearishEngulfing) return "Envolvente bajista";
        }

        if (body / range <= 0.10m) return "Doji / indecisión";
        if (lowerWick >= body * 2m && upperWick <= body && current.Close > current.Open)
            return "Rechazo inferior (martillo)";
        if (upperWick >= body * 2m && lowerWick <= body && current.Close < current.Open)
            return "Rechazo superior (estrella fugaz)";
        if (body / range >= 0.70m && current.Close > current.Open) return "Impulso alcista";
        if (body / range >= 0.70m && current.Close < current.Open) return "Impulso bajista";
        return "Sin figura dominante";
    }

    private static decimal Distance(IReadOnlyList<decimal> left, IReadOnlyList<decimal> right)
    {
        decimal sum = 0;
        for (var i = 0; i < left.Count; i++)
        {
            var difference = left[i] - right[i];
            sum += difference * difference;
        }

        return (decimal)Math.Sqrt((double)(sum / left.Count));
    }

    private static decimal AverageVolume(IReadOnlyList<CandleData> candles, int endExclusive, int period)
    {
        var start = Math.Max(0, endExclusive - period);
        if (endExclusive <= start) return 0;
        decimal sum = 0;
        for (var i = start; i < endExclusive; i++) sum += candles[i].Volume;
        return sum / (endExclusive - start);
    }

    private static decimal Median(IEnumerable<decimal> values)
    {
        var sorted = values.OrderBy(x => x).ToList();
        if (sorted.Count == 0) return 0;
        var middle = sorted.Count / 2;
        return sorted.Count % 2 == 0
            ? (sorted[middle - 1] + sorted[middle]) / 2m
            : sorted[middle];
    }

    private static decimal ReturnPercent(decimal from, decimal to) =>
        from > 0 ? (to - from) / from * 100m : 0m;

    private static decimal Clamp(decimal value, decimal minimum, decimal maximum) =>
        Math.Min(maximum, Math.Max(minimum, value));

    private static bool IsValid(CandleData candle) =>
        candle.Open > 0 && candle.High > 0 && candle.Low > 0 && candle.Close > 0 &&
        candle.High >= candle.Low && candle.High >= candle.Open && candle.High >= candle.Close &&
        candle.Low <= candle.Open && candle.Low <= candle.Close && candle.Volume >= 0;

    private static CandleMarketReading EmptyReading(IReadOnlyList<CandleData> candles, int horizon) => new()
    {
        Timestamp = candles.Count > 0 ? candles[^1].OpenTime : default,
        HorizonCandles = horizon
    };

    private sealed record FeaturePoint(
        int Index,
        decimal[] Features,
        decimal Ema20,
        decimal Ema50,
        decimal Ema200,
        decimal Adx,
        decimal AtrPercent,
        decimal RelativeVolume,
        decimal BodyRangeRatio,
        decimal CloseLocation,
        decimal DistanceFromEma20Atr);

    private sealed record Analog(decimal Distance, decimal ForwardReturnPercent);
}
