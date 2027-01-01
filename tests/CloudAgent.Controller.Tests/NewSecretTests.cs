using CloudAgent.Controller.Kubernetes;

namespace CloudAgent.Controller.Tests;

public sealed class NewSecretTests
{
    [Fact]
    public void Every_key_gets_a_random_value_of_its_own()
    {
        var values = new[] { NewSecret.Secret("keys", ["one", "two"]), NewSecret.Secret("keys", ["one", "two"]) }
            .SelectMany(secret => secret.StringData.Values).ToList();
        Assert.Equal(4, values.Distinct().Count());
        Assert.All(values, value => Assert.Matches("^[0-9a-f]{64}$", value));
    }

    /// <summary>Argo CD can take everything with this label for its own, and delete what isn't in the chart.</summary>
    [Fact]
    public void It_does_not_look_like_a_part_of_the_installation() =>
        Assert.DoesNotContain("app.kubernetes.io/instance", NewSecret.Secret("keys", ["one"]).Metadata.Labels.Keys);
}
