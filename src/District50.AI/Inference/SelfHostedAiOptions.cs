using System.Net;
using System.Net.Sockets;
using District50.Contracts;

namespace District50.AI.Inference;

/// <summary>
/// Configuration and runtime Zero-External-LLM-API firewall (NFR-03, ADR-004).
/// Strictly permits only localhost, private VPC/WireGuard IPs, or local/Docker service hostnames.
/// </summary>
public sealed class SelfHostedAiOptions
{
    private static readonly string[] ForbiddenCloudHostSuffixes =
    [
        "openai.com",
        "anthropic.com",
        "googleapis.com",
        "google.com",
        "openrouter.ai",
        "groq.com",
        "together.xyz",
        "together.ai",
        "mistral.ai",
        "cohere.ai",
        "cohere.com",
        "fireworks.ai",
        "replicate.com",
        "huggingface.co",
        "openai.azure.com",
        "amazonaws.com",
        "deepseek.com",
        "x.ai",
        "perplexity.ai"
    ];

    public string BaseUrl { get; set; } = "http://localhost:8000/v1";
    public string ModelId { get; set; } = "google/gemma-4-E2B-it";
    public int MaxActionTokens { get; set; } = 256;
    public int MaxRecapTokens { get; set; } = 256;
    public double Temperature { get; set; } = 0.25;
    public int RequestTimeoutSeconds { get; set; } = 14;

    /// <summary>
    /// Path to quantized INT8 nomic-embed-text-v1.5 ONNX model file for CPU embedding (ADR-004).
    /// </summary>
    public string OnnxEmbeddingModelPath { get; set; } = "./models/nomic-embed-text-v1.5/model_quantized.onnx";

    /// <summary>
    /// Path to BERT/Nomic WordPiece vocab.txt paired with the ONNX embedding model.
    /// </summary>
    public string OnnxEmbeddingVocabPath { get; set; } = "./models/nomic-embed-text-v1.5/vocab.txt";

    public int OnnxIntraOpThreads { get; set; } = Math.Max(1, Environment.ProcessorCount / 2);
    public string EmbeddingModelVersion { get; set; } = ShardKeys.DefaultEmbeddingModelVersion;

    /// <summary>
    /// Enforces NFR-03 at runtime: throws InvalidOperationException if BaseUrl targets any external/cloud LLM API.
    /// </summary>
    public Uri ValidateAndGetBaseUri()
    {
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException($"Invalid self-hosted AI BaseUrl '{BaseUrl}'. Expected http:// or https:// URI.");
        }

        var host = uri.IdnHost.TrimEnd('.');
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new InvalidOperationException("AI BaseUrl host cannot be empty.");
        }

        foreach (var forbidden in ForbiddenCloudHostSuffixes)
        {
            if (host.Equals(forbidden, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + forbidden, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"NFR-03 VIOLATION: External LLM API host '{host}' is strictly forbidden. District 50 requires 100% self-hosted open-weight inference.");
            }
        }

        if (!IsAllowedSelfHostedHost(host))
        {
            throw new InvalidOperationException(
                $"NFR-03 VIOLATION: Host '{host}' is not a loopback, RFC1918 private VPC, WireGuard/CGNAT, Docker service, or .local/.internal address.");
        }

        var normalized = uri.AbsoluteUri.EndsWith('/') ? uri.AbsoluteUri : uri.AbsoluteUri + "/";
        return new Uri(normalized, UriKind.Absolute);
    }

    private static bool IsAllowedSelfHostedHost(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".cluster.local", StringComparison.OrdinalIgnoreCase)
            || !host.Contains('.', StringComparison.Ordinal)) // Single-label Docker Compose service name (e.g. "vllm")
        {
            return true;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (IPAddress.IsLoopback(ip))
            {
                return true;
            }

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var bytes = ip.GetAddressBytes();
                return bytes[0] == 10                                               // 10.0.0.0/8 (RFC1918)
                    || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)        // 172.16.0.0/12 (RFC1918)
                    || (bytes[0] == 192 && bytes[1] == 168)                         // 192.168.0.0/16 (RFC1918)
                    || (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127);      // 100.64.0.0/10 (Tailscale/WireGuard CGNAT)
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                var bytes = ip.GetAddressBytes();
                return (bytes[0] & 0xFE) == 0xFC; // fc00::/7 Unique Local Address (ULA)
            }
        }

        return false;
    }
}
