namespace Futuros.Bot.Models;

public record CandleData
{
    public DateTime OpenTime { get; init; }
    public decimal Open { get; init; }
    public decimal High { get; init; }
    public decimal Low { get; init; }
    public decimal Close { get; init; }
    public decimal Volume { get; init; }

    // For Skender.Stock.Indicators compatibility
    public Skender.Stock.Indicators.IQuote ToQuote() => new Skender.Stock.Indicators.Quote
    {
        Date = OpenTime,
        Open = Open,
        High = High,
        Low = Low,
        Close = Close,
        Volume = Volume
    };
}
