namespace AppCharts.Model.Entities;

/// <summary>A daily reference rate (ECB, via Frankfurter): 1 unit of Base buys Rate units of Currency. Not per org.</summary>
public class FxRate
{
    public DateOnly Date { get; set; }
    public string Base { get; set; } = null!;
    public string Currency { get; set; } = null!;
    public decimal Rate { get; set; }
}
