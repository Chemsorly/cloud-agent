public class DeliberatelyFailing
{
    [Fact]
    public void Fails() => Assert.True(false);
}
