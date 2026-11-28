using System.Globalization;
using System.Text.RegularExpressions;

namespace transactionalsystem.Runtime;

/// <summary>Exact money (gherkin-ai K-03): a decimal with the ISO 4217 scale of its currency. Never a double.</summary>
public readonly partial record struct Money : IComparable<Money>
{
    private static readonly Dictionary<string, int> Scales = new() { ["BIF"] = 0, ["CLP"] = 0, ["DJF"] = 0, ["GNF"] = 0, ["ISK"] = 0, ["JPY"] = 0, ["KMF"] = 0, ["KRW"] = 0, ["PYG"] = 0, ["RWF"] = 0, ["UGX"] = 0, ["UYI"] = 0, ["VND"] = 0, ["VUV"] = 0, ["XAF"] = 0, ["XOF"] = 0, ["XPF"] = 0, ["BHD"] = 3, ["IQD"] = 3, ["JOD"] = 3, ["KWD"] = 3, ["LYD"] = 3, ["OMR"] = 3, ["TND"] = 3, ["CLF"] = 4, ["UYW"] = 4 };

    [GeneratedRegex(@"^-?\d{1,18}(\.\d+)?$")]
    private static partial Regex AmountText();

    public decimal Amount { get; }
    public string Currency { get; }

    public Money(decimal amount, string currency)
    {
        if (string.IsNullOrEmpty(currency) || !Regex.IsMatch(currency, "^[A-Z]{3}$")) throw new ArgumentException($"{currency} is not an ISO 4217 currency code");
        var scale = ScaleOf(currency);
        if (decimal.Round(amount, scale) != amount) throw new ArgumentException($"{currency} has {scale} decimals: {amount.ToString(CultureInfo.InvariantCulture)}");
        Amount = amount;
        Currency = currency;
    }

    public static int ScaleOf(string currency) => Scales.TryGetValue(currency.ToUpperInvariant(), out var s) ? s : 2;

    /// <summary>"1250.5" COP → 1250.50 COP.</summary>
    public static Money Of(string amount, string currency)
    {
        if (amount is null || !AmountText().IsMatch(amount.Trim())) throw new ArgumentException($"{amount} is not a decimal amount");
        return new Money(decimal.Parse(amount.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture), currency.ToUpperInvariant());
    }

    public static Money Zero(string currency) => new(0m, currency.ToUpperInvariant());

    private void Same(Money other)
    {
        if (other.Currency != Currency) throw new InvalidOperationException($"Cannot combine {Currency} and {other.Currency}");
    }

    public Money Plus(Money other) { Same(other); return new(Amount + other.Amount, Currency); }

    public Money Minus(Money other) { Same(other); return new(Amount - other.Amount, Currency); }

    /// <summary>Multiplies by a decimal factor ("0.19") and rounds to the currency's decimals, half to even.</summary>
    public Money Times(string factor) =>
        new(decimal.Round(Amount * decimal.Parse(factor, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture), ScaleOf(Currency), MidpointRounding.ToEven), Currency);

    public int CompareTo(Money other) { Same(other); return Amount.CompareTo(other.Amount); }

    public bool IsNegative => Amount < 0;

    /// <summary>The amount as text with the currency's decimals: "1250.50".</summary>
    public string Text => Amount.ToString("F" + ScaleOf(Currency), CultureInfo.InvariantCulture);

    public override string ToString() => $"{Text} {Currency}";
}
