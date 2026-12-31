using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace CloudAgent.Api.Tests;

public sealed class ProtectionTests
{
    private static Protection With(string key) => new(new ApiSettings
    {
        Postgres = "", ControllerKey = "", Login = new LoginSettings(), MasterKey = key
    });

    [Fact]
    public void Only_the_same_key_and_purpose_can_read_it()
    {
        var secret = With("one").CreateProtector("variables").Protect("ghp_secret");
        Assert.DoesNotContain("ghp_secret", secret);
        Assert.NotEqual(secret, With("one").CreateProtector("variables").Protect("ghp_secret"));

        Assert.Equal("ghp_secret", With("one").CreateProtector("variables").Unprotect(secret));
        Assert.ThrowsAny<CryptographicException>(() => With("two").CreateProtector("variables").Unprotect(secret));
        Assert.ThrowsAny<CryptographicException>(() => With("one").CreateProtector("cookie").Unprotect(secret));
    }

    [Fact]
    public void A_changed_value_is_refused()
    {
        var protector = With("one").CreateProtector("variables");
        var secret = protector.Protect([1, 2, 3]);
        secret[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(secret));
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect([1, 2, 3]));
    }
}
