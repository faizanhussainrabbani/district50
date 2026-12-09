using System.Globalization;
using System.Text.Json;
using District50.Contracts;
using District50.HeadlessSim.Simulation;

var shardId = GetArg(args, "--shard", "district-eval-det");
var seed = int.Parse(GetArg(args, "--seed", "42"), CultureInfo.InvariantCulture);
var days = int.Parse(GetArg(args, "--days", "7"), CultureInfo.InvariantCulture);
var agentCount = Math.Clamp(int.Parse(GetArg(args, "--agents", "50"), CultureInfo.InvariantCulture), 4, ShardKeys.MaxSeatsPerShard);
var planner = GetArg(args, "--planner", "deterministic");
var profileArg = GetArg(args, "--profile", "Balanced");
var inferenceUrl = GetArg(args, "--inference-url", "http://localhost:8000/v1");
var modelId = GetArg(args, "--model", "google/gemma-4-E2B-it");
var outputPath = GetArg(args, "--output", string.Empty);
var markdownOutputPath = GetArg(args, "--markdown-output", string.Empty);

var profile = Enum.TryParse<CohortProfile>(profileArg, ignoreCase: true, out var parsedProfile)
    ? parsedProfile
    : CohortProfile.Balanced;

var config = new SimulationConfig(
    shardId,
    seed,
    days,
    agentCount,
    planner,
    profile,
    inferenceUrl,
    modelId);

var report = await EmergentSimulationRunner.RunAsync(config);
var json = JsonSerializer.Serialize(report, EmergentSimulationRunner.IndentedJsonOptions);

if (!string.IsNullOrWhiteSpace(outputPath))
{
    var dir = Path.GetDirectoryName(outputPath);
    if (!string.IsNullOrWhiteSpace(dir))
    {
        Directory.CreateDirectory(dir);
    }

    await File.WriteAllTextAsync(outputPath, json);
}

var markdown = report.ToMarkdownReport();
if (!string.IsNullOrWhiteSpace(markdownOutputPath))
{
    var dir = Path.GetDirectoryName(markdownOutputPath);
    if (!string.IsNullOrWhiteSpace(dir))
    {
        Directory.CreateDirectory(dir);
    }

    await File.WriteAllTextAsync(markdownOutputPath, markdown);
}

Console.WriteLine(markdown);
return report.Gates.AllGatesPassed ? 0 : 1;

static string GetArg(string[] arguments, string flag, string defaultValue)
{
    for (var i = 0; i < arguments.Length - 1; i++)
    {
        if (string.Equals(arguments[i], flag, StringComparison.OrdinalIgnoreCase))
        {
            return arguments[i + 1];
        }
    }

    return defaultValue;
}
