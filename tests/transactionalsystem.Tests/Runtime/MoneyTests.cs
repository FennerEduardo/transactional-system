using transactionalsystem.Runtime;
using Xunit;

namespace transactionalsystem.Tests.Runtime;

public class MoneyTests
{
    [Fact]
    public void Keeps_exact_decimals_with_the_currency_scale()
    {
        Assert.Equal("1250.50", Money.Of("1250.5", "COP").Text);
        Assert.Equal("1250", Money.Of("1250", "JPY").Text);
        Assert.Equal("0.30", Money.Of("0.1", "USD").Plus(Money.Of("0.2", "USD")).Text);
    }

    [Fact]
    public void Refuses_more_decimals_than_the_currency_has_and_mixed_currencies()
    {
        Assert.Throws<ArgumentException>(() => Money.Of("10.5", "JPY"));
        Assert.Throws<ArgumentException>(() => Money.Of("1e3", "USD"));
        Assert.Throws<InvalidOperationException>(() => Money.Of("1", "USD").Plus(Money.Of("1", "EUR")));
    }

    [Fact]
    public void Rounds_half_to_even()
    {
        Assert.Equal("0.12", Money.Of("0.25", "USD").Times("0.5").Text);
        Assert.Equal("0.18", Money.Of("0.35", "USD").Times("0.5").Text);
        Assert.Equal("19.00", Money.Of("100.00", "COP").Times("0.19").Text);
    }
}
