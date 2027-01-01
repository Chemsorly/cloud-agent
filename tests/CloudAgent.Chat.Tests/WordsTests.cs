using CloudAgent.Contracts;

namespace CloudAgent.Chat.Tests;

public sealed class WordsTests
{
    [Theory]
    [InlineData(-1, "0 %")]
    [InlineData(0, "0 %")]
    [InlineData(0.4, "<1 %")]
    [InlineData(0.9, "<1 %")]
    [InlineData(1, "1 %")]
    [InlineData(25, "25 %")]
    [InlineData(100, "100 %")]
    public void A_percent_keeps_its_small_values_readable(double percent, string expected)
    {
        Assert.Equal(expected, Words.Percent(percent));
    }

    [Theory]
    [InlineData(-5, "0")]
    [InlineData(0, "0")]
    [InlineData(999, "999")]
    [InlineData(1_000, "1k")]
    [InlineData(21_000, "21k")]
    [InlineData(999_499, "999.5k")]
    [InlineData(1_000_000, "1M")]
    [InlineData(1_500_000, "1.5M")]
    public void Tokens_shrink_to_the_right_unit(long tokens, string expected)
    {
        Assert.Equal(expected, Words.Tokens(tokens));
    }

    [Theory]
    [InlineData("0.001752546", "USD", "$0.0018")]
    [InlineData("12.346", "USD", "$12.35")]
    [InlineData("2.5", "EUR", "€2.50")]
    [InlineData("0.5", " usd ", "$0.5")]
    [InlineData("1.5", "", "1.50")]
    [InlineData("0.5", "gbp", "0.5 GBP")]
    public void A_cost_has_its_currency(string amount, string currency, string expected)
    {
        Assert.Equal(expected, Words.Money(new Cost(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), currency)));
    }
}
