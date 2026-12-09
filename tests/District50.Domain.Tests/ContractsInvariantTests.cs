using System.Reflection;
using System.Text.Json;
using District50.Contracts;
using District50.Contracts.Actions;
using District50.Domain;
using Xunit;

namespace District50.Domain.Tests;

public sealed class ContractsInvariantTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void ContractsAssembly_NeverExposesPrivateMatchVector()
    {
        var contractsAssembly = typeof(ShardKeys).Assembly;
        var forbiddenNames = new[] { "privatematchvec", "private_match_vec" };

        foreach (var type in contractsAssembly.GetExportedTypes())
        {
            foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
            {
                Assert.DoesNotContain(
                    forbiddenNames,
                    bad => prop.Name.Contains(bad, StringComparison.OrdinalIgnoreCase));
            }

            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
            {
                Assert.DoesNotContain(
                    forbiddenNames,
                    bad => field.Name.Contains(bad, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    [Fact]
    public void DomainAssembly_HasZeroInfrastructureOrRuntimeDependencies()
    {
        var referencedAssemblies = typeof(DomainAssemblyMarker).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        var forbiddenPrefixes = new[]
        {
            "Microsoft.Orleans.Server",
            "Microsoft.Orleans.Runtime",
            "Npgsql",
            "Dapper",
            "Microsoft.ML.OnnxRuntime",
            "System.Net.Http"
        };

        foreach (var prefix in forbiddenPrefixes)
        {
            Assert.DoesNotContain(
                referencedAssemblies,
                name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void AgentDecisionEnvelopeSchema_IsValidJsonWithAllNineDiscriminatedActions()
    {
        using var doc = JsonDocument.Parse(InferenceSchemas.AgentDecisionEnvelopeJsonSchema);
        var root = doc.RootElement;

        Assert.False(root.GetProperty("additionalProperties").GetBoolean());

        var oneOf = root.GetProperty("properties").GetProperty("action").GetProperty("oneOf");
        Assert.Equal(9, oneOf.GetArrayLength());

        var schemaActionTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var branch in oneOf.EnumerateArray())
        {
            Assert.False(branch.GetProperty("additionalProperties").GetBoolean());
            var actionConst = branch.GetProperty("properties").GetProperty("action_type").GetProperty("const").GetString();
            Assert.NotNull(actionConst);
            schemaActionTypes.Add(actionConst!);
        }

        var enumWireNames = Enum.GetValues<ActionType>()
            .Select(v => JsonSerializer.Serialize(v, JsonOptions).Trim('"'))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(enumWireNames, schemaActionTypes);
    }

    [Fact]
    public void OvernightRecapSchema_IsValidStrictJson()
    {
        using var doc = JsonDocument.Parse(InferenceSchemas.OvernightRecapJsonSchema);
        var root = doc.RootElement;

        Assert.False(root.GetProperty("additionalProperties").GetBoolean());
        var required = root.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToHashSet();
        Assert.Contains("headline", required);
        Assert.Contains("highlights", required);
        Assert.Contains("suggested_human_focus", required);
    }

    [Theory]
    [MemberData(nameof(GetAllSampleActionEnvelopes))]
    public void AgentDecisionEnvelope_RoundTripsAllNineActionTypes(AgentDecisionEnvelope sample, string expectedDiscriminator)
    {
        var json = JsonSerializer.Serialize(sample, JsonOptions);
        Assert.Contains($"\"action_type\":\"{expectedDiscriminator}\"", json, StringComparison.Ordinal);

        var deserialized = JsonSerializer.Deserialize<AgentDecisionEnvelope>(json, JsonOptions);
        Assert.NotNull(deserialized);
        Assert.Equal(sample.IntentSummary, deserialized!.IntentSummary);
        Assert.Equal(sample.PublicThought, deserialized.PublicThought);
        Assert.Equal(sample.Action.ActionKind, deserialized.Action.ActionKind);
    }

    public static IEnumerable<object[]> GetAllSampleActionEnvelopes()
    {
        var sampleProposalId = Guid.NewGuid().ToString("D");

        yield return [new AgentDecisionEnvelope("Build starter cabin", "Laying timber beams today.", new StartBuildAction(14, "RES_T1_TIMBER_CABIN")), "START_BUILD"];
        yield return [new AgentDecisionEnvelope("Trade wood for stone", "Anyone up for a swap?", new ProposeTradeAction("res-02", ResourceType.Timber, 8, ResourceType.Stone, 6)), "PROPOSE_TRADE"];
        yield return [new AgentDecisionEnvelope("Pave our lane", "Cobblestone would brighten Maple Lane.", new ProposeRoadUpgradeAction("road-s1-p1", "ROAD_T1_COBBLESTONE", ["res-02"])), "PROPOSE_ROAD_UPGRADE"];
        yield return [new AgentDecisionEnvelope("Pitch corner cafe", "Let's build a cozy cafe at West Plaza!", new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", ["res-02", "res-03"], "Warm neighborhood cafe for Maple & Birch residents.")), "PITCH_LANDMARK"];
        yield return [new AgentDecisionEnvelope("Swap to quieter street", "Seeking a garden block.", new ProposePlotSwapAction("res-09", 9, "My aesthetic aligns better with Maple Lane.")), "PROPOSE_PLOT_SWAP"];
        yield return [new AgentDecisionEnvelope("Quiet garden quarter", "Proposing Maple Garden Covenant.", new ProposeZoningAction("Maple Quiet Quarter", [1, 2, 11, 12], [AestheticTag.GardenCottage, AestheticTag.MinimalistTimber], 3, 0.5, false)), "PROPOSE_ZONING"];
        yield return [new AgentDecisionEnvelope("Accept stone trade", "Fair offer, deal!", new RespondProposalAction(sampleProposalId, ProposalDecision.Accept, null, null, null, null, false)), "RESPOND_PROPOSAL"];
        yield return [new AgentDecisionEnvelope("Vote yes on covenant", "Keeping our street peaceful.", new CastVoteAction(sampleProposalId, VoteChoice.Approve, null)), "CAST_VOTE"];
        yield return [new AgentDecisionEnvelope("Scout adjacent plots", "Strolling down the promenade.", new IdleScoutAction(ScoutFocus.Neighbors)), "IDLE_SCOUT"];
    }

    [Fact]
    public void ShardKeys_ValidatesPlotAndLandmarkBounds()
    {
        Assert.Equal("district-01:14", ShardKeys.PlotKey("district-01", 14));
        Assert.Equal("district-01:LM-1", ShardKeys.LandmarkKey("district-01", "LM-1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => ShardKeys.PlotKey("district-01", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ShardKeys.PlotKey("district-01", 51));
        Assert.Throws<ArgumentException>(() => ShardKeys.LandmarkKey("district-01", "LM-99"));
    }
}
