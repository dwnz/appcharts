namespace AppCharts.Services;

public static class Money
{
    // Minor units follow Stripe's convention, the ledger's unit. Stripe's zero-decimal currencies are whole units.
    // ISK, HUF, TWD and UGX are sent by Stripe with two decimals, so they're not on this list. Other connectors
    // convert their stores' amounts into this convention.
    private static readonly HashSet<string> ZeroDecimal =
    [
        "BIF", "CLP", "DJF", "GNF", "JPY", "KMF", "KRW", "MGA", "PYG", "RWF", "VND", "VUV", "XAF", "XOF", "XPF"
    ];

    private static readonly HashSet<string> ThreeDecimal = ["BHD", "JOD", "KWD", "OMR", "TND"];

    public static int Exponent(string currency)
    {
        var c = currency.ToUpperInvariant();
        return ZeroDecimal.Contains(c) ? 0 : ThreeDecimal.Contains(c) ? 3 : 2;
    }

    public static decimal ToMajor(long minor, string currency) => minor / Pow10(Exponent(currency));

    public static long ToMinor(decimal major, string currency) =>
        (long)Math.Round(major * Pow10(Exponent(currency)), MidpointRounding.AwayFromZero);

    private static decimal Pow10(int e) => e switch { 0 => 1m, 2 => 100m, 3 => 1000m, _ => (decimal)Math.Pow(10, e) };
}
