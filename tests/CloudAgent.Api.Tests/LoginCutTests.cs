namespace CloudAgent.Api.Tests;

public sealed class LoginCutTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    [InlineData(100)]
    public void A_value_of_at_most_100_characters_stays_as_it_is(int length)
    {
        var value = new string('a', length);
        Assert.Equal(value, Login.Cut(value));
    }

    [Fact]
    public void A_long_value_ends_after_100_characters()
    {
        var value = new string('a', 100) + "b";
        Assert.Equal(new string('a', 100), Login.Cut(value));
    }

    [Fact]
    public void A_surrogate_pair_at_the_end_is_not_cut_in_half()
    {
        var value = new string('a', 99) + "\U0001F600" + new string('b', 10);
        Assert.Equal(new string('a', 99), Login.Cut(value));
    }
}
