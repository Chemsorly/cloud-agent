using System.Text.Json;

namespace CloudAgent.Acp;

/// <summary>The other side answered a request with an error.</summary>
public sealed class AcpErrorException(int code, string message, JsonElement? data = null)
    : Exception($"{message} ({code})")
{
    public int Code { get; } = code;

    /// <summary>The <c>data</c> of the error, when it had one.</summary>
    public JsonElement? ErrorData { get; } = data;
}

/// <summary>The connection ended while an answer was still outstanding, or before a message was sent.</summary>
public sealed class AcpClosedException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>JSON-RPC error codes ACP uses.</summary>
public static class AcpErrorCodes
{
    public const int MethodNotFound = -32601;
    public const int InternalError = -32603;
    public const int AuthRequired = -32000;
    public const int RequestCancelled = -32800;
}
