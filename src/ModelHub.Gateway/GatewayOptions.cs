namespace ModelHub.Gateway;

/// <summary>
/// Configuration for the loopback-only OpenAI-compatible HTTP gateway.
/// </summary>
public sealed class GatewayOptions
{
    public const int DefaultPort = 3101;
    public const long DefaultMaxRequestBodyBytes = 20L * 1024L * 1024L;

    /// <summary>
    /// TCP port on 127.0.0.1. Use 0 for ephemeral port assignment in tests.
    /// </summary>
    public int Port { get; set; } = DefaultPort;

    /// <summary>
    /// Maximum allowed HTTP request body size (default 20 MB per spec).
    /// </summary>
    public long MaxRequestBodyBytes { get; set; } = DefaultMaxRequestBodyBytes;
}
