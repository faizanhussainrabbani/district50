using District50.AI;
using District50.AI.Inference;
using Xunit;

namespace District50.Eval.Tests;

[Trait("Category", "NFR03")]
public sealed class ZeroExternalApiFirewallTests
{
    [Theory]
    [InlineData("https://api.openai.com/v1")]
    [InlineData("https://api.anthropic.com/v1")]
    [InlineData("https://generativelanguage.googleapis.com/v1beta")]
    [InlineData("https://us-central1-aiplatform.googleapis.com/v1")]
    [InlineData("https://openrouter.ai/api/v1")]
    [InlineData("https://api.groq.com/openai/v1")]
    [InlineData("https://api.together.xyz/v1")]
    [InlineData("https://api.mistral.ai/v1")]
    [InlineData("https://my-resource.openai.azure.com/openai")]
    [InlineData("https://bedrock-runtime.us-east-1.amazonaws.com")]
    [InlineData("https://api.deepseek.com/v1")]
    [InlineData("https://public-random-llm.example.com/v1")]
    public void SelfHostedOptions_HardBlocksAllExternalCloudLlmApis(string forbiddenUrl)
    {
        var options = new SelfHostedAiOptions { BaseUrl = forbiddenUrl };
        var ex = Assert.Throws<InvalidOperationException>(() => options.ValidateAndGetBaseUri());
        Assert.Contains("NFR-03", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://localhost:8000/v1")]
    [InlineData("http://127.0.0.1:8000/v1")]
    [InlineData("http://[::1]:8000/v1")]
    [InlineData("http://10.0.1.42:8000/v1")]
    [InlineData("http://172.20.0.5:8000/v1")]
    [InlineData("http://192.168.1.50:8000/v1")]
    [InlineData("http://100.80.12.4:8000/v1")]
    [InlineData("http://vllm:8000/v1")]
    [InlineData("http://gemma4.internal:8000/v1")]
    [InlineData("http://gpu-node.local:8000/v1")]
    public void SelfHostedOptions_AllowsLoopbackPrivateVpcWireGuardAndDockerHosts(string allowedUrl)
    {
        var options = new SelfHostedAiOptions { BaseUrl = allowedUrl };
        var uri = options.ValidateAndGetBaseUri();
        Assert.EndsWith("/", uri.AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public void AiAssembly_ContainsZeroExternalCloudLlmSdkDependencies()
    {
        var refs = typeof(AiAssemblyMarker).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        var forbiddenSdks = new[] { "OpenAI", "Anthropic", "Azure.AI", "Google.Cloud.AIPlatform", "Google.GenAI", "Mscc.GenerativeAI" };
        foreach (var sdk in forbiddenSdks)
        {
            Assert.DoesNotContain(refs, name => name.StartsWith(sdk, StringComparison.OrdinalIgnoreCase));
        }
    }
}
