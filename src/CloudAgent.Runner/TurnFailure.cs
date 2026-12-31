using CloudAgent.Acp;
using CloudAgent.Contracts;

namespace CloudAgent.Runner;

/// <summary>Agents have no code of their own for a used-up limit or an expired login, only a text.</summary>
internal static class TurnFailure
{
    private static readonly string[] Limit =
        ["insufficient credits", "usage limit", "hit your limit", "limit reached", "rate limit", "out of credits"];
    private static readonly string[] Login =
        ["authentication required", "please run /login", "oauth token has expired", "invalid api key", "not logged in"];

    public static TurnEnd ReasonOf(Exception error) =>
        error is AcpErrorException { Code: AcpErrorCodes.AuthRequired } || Has(error, Login) ? TurnEnd.LoginExpired
        : Has(error, Limit) ? TurnEnd.LimitReached
        : TurnEnd.Failed;

    public static string TextOf(Exception error) => error switch
    {
        AcpClosedException => "The agent stopped unexpectedly.",
        AcpErrorException acp => acp.Message[..acp.Message.LastIndexOf(" (", StringComparison.Ordinal)],
        _ => error.Message
    };

    private static bool Has(Exception error, string[] texts) =>
        texts.Any(t => error.Message.Contains(t, StringComparison.OrdinalIgnoreCase));
}
