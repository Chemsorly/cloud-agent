using CloudAgent.Acp;
using CloudAgent.Contracts;

namespace CloudAgent.Runner;

/// <summary>Claude says which limit is used up. Other agents only have a text for it.</summary>
internal static class TurnFailure
{
    private static readonly string[] Limit =
        ["insufficient credits", "usage limit", "hit your limit", "limit reached", "rate limit", "out of credits"];
    private static readonly string[] Login =
        ["authentication required", "please run /login", "oauth token has expired", "invalid api key", "not logged in"];

    public static TurnEnd ReasonOf(Exception error) =>
        error is AcpErrorException { Code: AcpErrorCodes.AuthRequired } || Has(error, Login) ? TurnEnd.LoginExpired
        : IsLimit(error) ? TurnEnd.LimitReached
        : TurnEnd.Failed;

    public static string TextOf(Exception error) => error switch
    {
        AcpClosedException => "The agent stopped unexpectedly.",
        AcpErrorException acp => acp.Message[..acp.Message.LastIndexOf(" (", StringComparison.Ordinal)],
        _ => error.Message
    };

    /// <summary>A server that is busy for a moment has the same code and a similar text, but names no limit.</summary>
    private static bool IsLimit(Exception error)
    {
        var data = (error as AcpErrorException)?.ErrorData?.ToNode();
        return data.Text("errorKind") is not null
            ? data.Text("meterId") is not null
            : data.Text("errorName") == "provider.quota" || Has(error, Limit);
    }

    private static bool Has(Exception error, string[] texts) =>
        texts.Any(t => error.Message.Contains(t, StringComparison.OrdinalIgnoreCase));
}
