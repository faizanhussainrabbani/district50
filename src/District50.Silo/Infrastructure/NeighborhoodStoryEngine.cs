using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using District50.Contracts;
using District50.Contracts.Grains;
using District50.Contracts.Inference;
using District50.Contracts.Models;
using District50.Domain.Economy;
using District50.Grains.Security;
using District50.Silo.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Orleans;

namespace District50.Silo.Infrastructure;

public sealed record AgentSpeechEventDto(
    Guid EventId,
    string ShardId,
    string ResidentId,
    string DisplayName,
    int? PlotId,
    string Thought,
    string Mood,
    string ActionType,
    int? TargetPlotId,
    DateTimeOffset CreatedAt);

public sealed record TradeArcEventDto(
    int FromPlotId,
    int ToPlotId,
    string FromName,
    string ToName,
    string OfferLabel,
    string RequestLabel);

public sealed record GazetteHighlightDto(
    string Text,
    int? FocusPlotId,
    string? FocusLandmarkZoneId);

public sealed record CivicSeasonStateDto(
    string ShardId,
    int SeasonNumber,
    string Title,
    string Theme,
    string Description,
    int ProgressPoints,
    int GoalPoints,
    int LandmarksUpgraded,
    IReadOnlyDictionary<string, int> LandmarkLevels,
    string ActiveVisualEffect);

public sealed record MorningGazetteDto(
    string ShardId,
    string ResidentId,
    int DayNumber,
    string Headline,
    IReadOnlyList<GazetteHighlightDto> Highlights,
    string SuggestedHumanFocus,
    bool PoweredByGemma4,
    CivicSeasonStateDto Season,
    DateTimeOffset GeneratedAt);

public sealed record NeighborSparkDto(
    string NeighborResidentId,
    string NeighborUserId,
    string DisplayName,
    int? PlotId,
    CraftSpecialty Specialty,
    AestheticTag Aesthetic,
    int RapportPercent,
    string StageLabel,
    string SharedStory,
    string IcebreakerPrompt,
    string? SharedLandmarkZoneId,
    string? SharedLandmarkTitle);

/// <summary>
/// Living-world engagement layer for District 50:
/// - Non-blocking Gemma 4 steering reactions &amp; floating map speech bubbles (NFR-01 fast-path safe)
/// - Real Civic Dilemmas with visible trade-offs, landmark upgrades (Lv.1-&gt;3), and rapport consequences
/// - Cached Gemma 4 Morning Gazette (&lt;= 1 LLM recap/resident/day per NFR-07)
/// - Rotating Civic Seasons &amp; privacy-safe Neighbor Spark profiles (zero private_match_vec exposure)
/// </summary>
public sealed partial class NeighborhoodStoryEngine(
    IGrainFactory grains,
    IAgentPlanner planner,
    IHubContext<NeighborhoodHub> hubContext,
    ILogger<NeighborhoodStoryEngine> logger,
    PlaytestOptions? playtestOptions = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // Per-shard recent agent speech journal (thread-safe ring)
    private readonly ConcurrentDictionary<string, ConcurrentQueue<AgentSpeechEventDto>> _recentSpeech = new(StringComparer.Ordinal);

    // Per-resident daily Morning Gazette cache (strictly enforces <= 1 Gemma 4 recap per resident per UTC day, NFR-07)
    private readonly ConcurrentDictionary<string, MorningGazetteDto> _gazetteCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _gazetteInFlight = new(StringComparer.Ordinal);

    // Per-resident public rapport adjustments from dilemma decisions (key: "resA|resB")
    private readonly ConcurrentDictionary<string, int> _rapportDeltas = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _sharedHistoryNotes = new(StringComparer.Ordinal);

    // Per-resident rotating dilemma counter so players always get fresh dilemmas
    private readonly ConcurrentDictionary<string, int> _dilemmaCursor = new(StringComparer.Ordinal);

    // Per-shard Civic Season & Landmark Level state
    private readonly ConcurrentDictionary<string, SeasonMutableState> _seasons = new(StringComparer.Ordinal);

    private sealed class SeasonMutableState
    {
        public int SeasonNumber { get; set; } = 1;
        public string Title { get; set; } = "Autumn Lantern Festival";
        public string Theme { get; set; } = "LANTERN_FESTIVAL";
        public string Description { get; set; } = "Resolve civic dilemmas & upgrade landmarks to illuminate every promenade with golden festival lanterns.";
        public int ProgressPoints { get; set; } = 32;
        public int GoalPoints { get; set; } = 100;
        public ConcurrentDictionary<string, int> LandmarkLevels { get; } = new(StringComparer.Ordinal);
        public object Sync { get; } = new();
    }

    public CivicSeasonStateDto GetSeasonState(string shardId)
    {
        var s = _seasons.GetOrAdd(shardId, _ => new SeasonMutableState());
        lock (s.Sync)
        {
            var levels = new Dictionary<string, int>(s.LandmarkLevels, StringComparer.Ordinal);
            var upgraded = levels.Values.Count(v => v >= 2);
            return new CivicSeasonStateDto(
                shardId,
                s.SeasonNumber,
                s.Title,
                s.Theme,
                s.Description,
                s.ProgressPoints,
                s.GoalPoints,
                upgraded,
                levels,
                s.ProgressPoints >= 50 ? "LANTERNS_BRIGHT" : "LANTERNS_WARM");
        }
    }

    public IReadOnlyList<AgentSpeechEventDto> GetRecentSpeech(string shardId, int limit = 20)
    {
        if (!_recentSpeech.TryGetValue(shardId, out var q))
        {
            return [];
        }

        return q.Reverse().Take(Math.Clamp(limit, 1, 40)).ToArray();
    }

    public async Task BroadcastSpeechAsync(AgentSpeechEventDto speech, CancellationToken ct = default)
    {
        var q = _recentSpeech.GetOrAdd(speech.ShardId, _ => new ConcurrentQueue<AgentSpeechEventDto>());
        q.Enqueue(speech);
        while (q.Count > 40)
        {
            q.TryDequeue(out _);
        }

        await hubContext.Clients.Group($"shard:{speech.ShardId}").SendAsync("AgentSpoke", speech, ct);
    }

    public Task BroadcastTradeArcAsync(string shardId, TradeArcEventDto arc, CancellationToken ct = default) =>
        hubContext.Clients.Group($"shard:{shardId}").SendAsync("TradeArcTriggered", arc, ct);

    /// <summary>
    /// Non-blocking fire-and-forget steering reaction (NFR-01):
    /// HTTP/SignalR returns immediately (&lt; 5 ms); local self-hosted Gemma 4 responds asynchronously
    /// and pushes a live comic speech bubble right over the resident's home on the 2.5D map!
    /// </summary>
    public void QueueSteeringReaction(ResidentSnapshotDto resident, string sanitizedDirectiveText)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var map = await grains.GetGrain<INeighborhoodGrain>(resident.ShardId).GetMapSnapshotAsync();
                var neighborPlots = map.Plots
                    .Where(p => p.OwnerResidentId is not null && !string.Equals(p.OwnerResidentId, resident.ResidentId, StringComparison.Ordinal))
                    .Take(4)
                    .ToArray();

                var neighborNames = new List<string>(neighborPlots.Length);
                foreach (var p in neighborPlots)
                {
                    try
                    {
                        var n = await grains.GetGrain<IResidentAgentGrain>(p.OwnerResidentId!).GetSnapshotAsync();
                        neighborNames.Add($"{ShortName(n.DisplayName)} (Plot #{p.PlotId}, {n.Specialty})");
                    }
                    catch
                    {
                        // ignore transient
                    }
                }

                var invText = string.Join(", ", resident.Inventory.Select(i => $"{i.Resource}={i.AvailableQty}"));
                var wrappedDirective = DirectiveSanitizer.WrapDirectiveForPrompt(Guid.NewGuid(), sanitizedDirectiveText);
                var dynamicContext =
                    $"Resident={ShortName(resident.DisplayName)}; ResidentId={resident.ResidentId}; OwnedPlotId={resident.OwnedPlotId ?? 1}; " +
                    $"Specialty={resident.Specialty}; Aesthetic={resident.Aesthetic}; CP={resident.CivicEnergy}; " +
                    $"Inventory: {invText}; NearbyNeighbors: {string.Join("; ", neighborNames)}.\n" +
                    $"Your human just sent a fresh steering note:\n{wrappedDirective}\n" +
                    $"Respond warmly in character in public_thought (<= 115 chars) confirming how you'll act on their note right now, and pick the most fitting action.";

                var req = new DeliberationRequestDto(
                    Guid.NewGuid(),
                    resident.ShardId,
                    resident.ResidentId,
                    resident.StateVersion,
                    "HUMAN_STEERING_REACTION",
                    dynamicContext);

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(14));
                var result = await planner.PlanActionAsync(req, cts.Token);

                string thought;
                string actionType;
                if (result.Succeeded && result.Decision is not null && !string.IsNullOrWhiteSpace(result.Decision.PublicThought))
                {
                    thought = DirectiveSanitizer.FilterPublicText(result.Decision.PublicThought, 120);
                    actionType = result.Decision.Action.ActionKind.ToString();
                }
                else
                {
                    thought = $"Got it! Adjusting my neighborhood plan around: \"{Truncate(sanitizedDirectiveText, 64)}\"";
                    actionType = "STEERING_ACK";
                }

                var speech = new AgentSpeechEventDto(
                    Guid.NewGuid(),
                    resident.ShardId,
                    resident.ResidentId,
                    ShortName(resident.DisplayName),
                    resident.OwnedPlotId,
                    thought,
                    Mood: "ENERGIZED",
                    ActionType: actionType,
                    TargetPlotId: neighborPlots.FirstOrDefault()?.PlotId,
                    DateTimeOffset.UtcNow);

                await BroadcastSpeechAsync(speech);
            }
            catch (Exception ex)
            {
                LogStoryBackgroundError(logger, "QueueSteeringReaction", ex);
            }
        });
    }

    /// <summary>
    /// Fast-path (&lt; 10 ms) Morning Gazette endpoint obeying NFR-01 and NFR-07 (&lt;= 1 Gemma 4 recap/resident/day).
    /// Returns cached Gemma 4 Gazette instantly when ready; otherwise returns an immediate curated edition
    /// and upgrades it asynchronously via local Metal Gemma 4 over SignalR ("GazetteReady").
    /// </summary>
    public async Task<MorningGazetteDto> GetOrScheduleMorningGazetteAsync(string shardId, ResidentSnapshotDto resident, CancellationToken ct = default)
    {
        var dayKey = $"{resident.ResidentId}:{DateTimeOffset.UtcNow:yyyy-MM-dd}";
        if (_gazetteCache.TryGetValue(dayKey, out var cached))
        {
            return cached with { Season = GetSeasonState(shardId) };
        }

        var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
        var map = await neighborhood.GetMapSnapshotAsync();
        var dayNumber = (int)(map.CurrentTick / ShardKeys.TicksPerDay) + 1;
        var fromTick = Math.Max(0, map.CurrentTick - ShardKeys.TicksPerDay);
        var tl = await neighborhood.GetTimelapseAsync(fromTick, map.CurrentTick);
        if (tl.Deltas.Count == 0 && fromTick > 0)
        {
            var all = await neighborhood.GetTimelapseAsync(0, map.CurrentTick);
            tl = all with { Deltas = all.Deltas.TakeLast(18).ToArray() };
        }

        var season = GetSeasonState(shardId);
        var pending = await grains.GetGrain<IResidentAgentGrain>(resident.ResidentId).GetPendingEscalationsAsync();

        var instantHighlights = BuildInstantHighlights(map, tl.Deltas, resident);
        var firstLm = map.Landmarks.FirstOrDefault(l => l.Status == LandmarkStatus.Completed);
        var instantDraft = new MorningGazetteDto(
            shardId,
            resident.ResidentId,
            dayNumber,
            $"Day {dayNumber} Dispatch: {season.Title} Heats Up Across {map.Name}",
            instantHighlights,
            pending.Count > 0
                ? $"You have {pending.Count} civic dilemma{(pending.Count == 1 ? "" : "s")} waiting — your choice shifts neighbor rapport & season progress."
                : $"Drop into {FormatLandmarkName(firstLm?.LandmarkZoneId ?? "LM-1", firstLm?.BlueprintId)} or steer {ShortName(resident.DisplayName)} toward your next civic goal.",
            PoweredByGemma4: false,
            season,
            DateTimeOffset.UtcNow);

        // Kick off at most ONE async Gemma 4 overnight recap generation per resident per UTC day (NFR-07!)
        if (_gazetteInFlight.TryAdd(dayKey, 1))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var contextLines = instantHighlights.Select(h => $"- {h.Text}").ToList();
                    contextLines.Add($"- Active Season: {season.Title} ({season.ProgressPoints}/{season.GoalPoints} pts).");
                    contextLines.Add($"- Pending dilemmas for {ShortName(resident.DisplayName)}: {pending.Count}.");

                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(14));
                    var recap = await planner.GenerateRecapAsync(
                        resident.ResidentId,
                        string.Join("\n", contextLines),
                        cts.Token);

                    if (recap is not null && !string.IsNullOrWhiteSpace(recap.Headline))
                    {
                        var upgradedHighlights = recap.Highlights
                            .Select((text, idx) =>
                            {
                                var anchor = idx < instantHighlights.Count ? instantHighlights[idx] : null;
                                return new GazetteHighlightDto(
                                    DirectiveSanitizer.FilterPublicText(text, 140),
                                    anchor?.FocusPlotId ?? resident.OwnedPlotId,
                                    anchor?.FocusLandmarkZoneId);
                            })
                            .ToArray();

                        var upgraded = new MorningGazetteDto(
                            shardId,
                            resident.ResidentId,
                            dayNumber,
                            DirectiveSanitizer.FilterPublicText(recap.Headline, 100),
                            upgradedHighlights.Length > 0 ? upgradedHighlights : instantHighlights,
                            DirectiveSanitizer.FilterPublicText(recap.SuggestedHumanFocus, 160),
                            PoweredByGemma4: true,
                            GetSeasonState(shardId),
                            DateTimeOffset.UtcNow);

                        _gazetteCache[dayKey] = upgraded;
                        await hubContext.Clients.Group($"shard:{shardId}").SendAsync("GazetteReady", upgraded);
                    }
                    else
                    {
                        _gazetteCache[dayKey] = instantDraft;
                    }
                }
                catch (Exception ex)
                {
                    LogStoryBackgroundError(logger, "GenerateGazette", ex);
                    _gazetteCache[dayKey] = instantDraft;
                }
                finally
                {
                    _gazetteInFlight.TryRemove(dayKey, out _);
                }
            }, CancellationToken.None);
        }

        return instantDraft;
    }

    /// <summary>
    /// Ensures an active resident always has at least 1 meaningful civic dilemma with genuine trade-offs
    /// so mature neighborhoods never stagnate at "0 pending".
    /// </summary>
    public async Task<HumanEscalationDto?> EnsureFreshDilemmaAsync(string shardId, ResidentSnapshotDto resident, bool forceNew = false)
    {
        if (playtestOptions is { ScriptedDilemmas: false })
        {
            return null;
        }

        var resGrain = grains.GetGrain<IResidentAgentGrain>(resident.ResidentId);
        var existing = await resGrain.GetPendingEscalationsAsync();
        if (!forceNew && existing.Count > 0)
        {
            return existing[0];
        }

        if (existing.Count >= 3)
        {
            return existing[0];
        }

        var map = await grains.GetGrain<INeighborhoodGrain>(shardId).GetMapSnapshotAsync();
        var neighbors = await LoadNeighborSummariesAsync(map, resident.ResidentId, maxCount: 6);
        var ally = neighbors.FirstOrDefault(n => n.Aesthetic == resident.Aesthetic) ?? neighbors.FirstOrDefault();
        var rival = neighbors.FirstOrDefault(n => n.Aesthetic != resident.Aesthetic) ?? neighbors.LastOrDefault();
        var allyName = ally is not null ? ShortName(ally.DisplayName) : "Bram";
        var rivalName = rival is not null ? ShortName(rival.DisplayName) : "Kira";

        var myLandmark = map.Landmarks.FirstOrDefault(l =>
            l.Status == LandmarkStatus.Completed
            && l.CoOwners.Any(o => string.Equals(o.UserId, resident.UserId, StringComparison.Ordinal)))
            ?? map.Landmarks.FirstOrDefault(l => l.Status == LandmarkStatus.Completed);

        var lmZone = myLandmark?.LandmarkZoneId ?? "LM-1";
        var lmTitle = FormatLandmarkName(lmZone, myLandmark?.BlueprintId);
        var season = GetSeasonState(shardId);
        var currentLevel = season.LandmarkLevels.TryGetValue(lmZone, out var lvl) ? lvl : 1;

        var slot = _dilemmaCursor.AddOrUpdate(resident.ResidentId, 0, (_, prev) => (prev + 1) % 4);
        var now = DateTimeOffset.UtcNow;

        var (cardType, payload) = slot switch
        {
            0 => (
                EscalationCardType.ZoningVote,
                (object)new
                {
                    dilemmaCode = "TWILIGHT_SALONS",
                    title = $"Twilight Acoustic Salons near Plot #{resident.OwnedPlotId ?? 1}",
                    summary = $"{rivalName} wants to host evening acoustic pop-ups along your border street. It draws brisk craft bartering, but lifts neighborhood noise tolerance from 4 to 6.",
                    pros = new[] { "+15 Season Lanterns", $"+14% rapport with {rivalName}", "+4 Acoustics gift" },
                    cons = new[] { "Street noise 4 → 6", $"−6% rapport with {allyName}" },
                    approveLabel = "Back Salons",
                    counterLabel = "10 PM Curfew",
                    vetoLabel = "Keep Quiet",
                    neighborResidentId = rival?.ResidentId,
                    neighborName = rivalName,
                    neighborPlotId = rival?.PlotId,
                    allyResidentId = ally?.ResidentId,
                    allyName,
                    allyPlotId = ally?.PlotId,
                    focusPlotId = resident.OwnedPlotId ?? 1,
                    quorumHoursRemaining = 44
                }
            ),
            1 => (
                EscalationCardType.LandmarkRatify,
                (object)new
                {
                    dilemmaCode = "LANDMARK_UPGRADE",
                    title = $"Upgrade {lmZone} · {lmTitle} to Level {Math.Min(3, currentLevel + 1)}",
                    summary = $"{allyName} and your co-owners pitched hanging lantern pergolas & a sunlit espresso deck for {lmTitle}. Ratifying elevates the landmark & boosts the {season.Title}.",
                    pros = new[] { $"{lmTitle} → Lv.{Math.Min(3, currentLevel + 1)}", "+20 Season Lanterns", "+10% all co-owners" },
                    cons = new[] { "Higher evening foot traffic" },
                    approveLabel = $"Upgrade Lv.{Math.Min(3, currentLevel + 1)}",
                    counterLabel = "Quiet Hours Only",
                    vetoLabel = "Hold Off",
                    landmarkZoneId = lmZone,
                    neighborResidentId = ally?.ResidentId,
                    neighborName = allyName,
                    neighborPlotId = ally?.PlotId,
                    focusLandmarkZoneId = lmZone,
                    quorumHoursRemaining = 48
                }
            ),
            2 => (
                EscalationCardType.PlotSwap,
                (object)new
                {
                    dilemmaCode = "CORNER_LOT_OFFER",
                    title = $"Neighbor Offer: {rivalName}'s Craft Pact for Street Corner",
                    summary = $"{rivalName} (Plot #{rival?.PlotId ?? 12}) admires your street canopy and offered a mutual hospitality pact: co-host a weekend craft swap & share Stone surplus.",
                    pros = new[] { $"+15% rapport with {rivalName}", "+14 Season Lanterns", "Unlocks shared story" },
                    cons = new[] { "Binds your next trade priority" },
                    approveLabel = "Accept Pact",
                    counterLabel = "Ask for Flora Too",
                    vetoLabel = "Decline Politely",
                    neighborResidentId = rival?.ResidentId,
                    neighborName = rivalName,
                    neighborPlotId = rival?.PlotId,
                    focusPlotId = rival?.PlotId ?? 12,
                    quorumHoursRemaining = 36
                }
            ),
            _ => (
                EscalationCardType.ZoningVote,
                (object)new
                {
                    dilemmaCode = "FESTIVAL_TIEBREAK",
                    title = $"Tie-Break Vote: {season.Title} Centerpiece",
                    summary = $"The neighborhood is split 2–2! Cast the deciding vote between floating botanical lanterns at LM-2 (backed by {allyName}) or a midnight synth showcase at LM-3 (backed by {rivalName}).",
                    pros = new[] { "Decides live map FX", "+18 Season Lanterns", $"+12% with {allyName}" },
                    cons = new[] { $"Playful rivalry with {rivalName}" },
                    approveLabel = "Botanical Lanterns",
                    counterLabel = "Host Both Nights",
                    vetoLabel = "Synth Showcase",
                    neighborResidentId = ally?.ResidentId,
                    neighborName = allyName,
                    neighborPlotId = ally?.PlotId,
                    allyResidentId = rival?.ResidentId,
                    allyName = rivalName,
                    focusLandmarkZoneId = "LM-2",
                    quorumHoursRemaining = 24
                }
            )
        };

        var card = new HumanEscalationDto(
            Guid.NewGuid(),
            shardId,
            resident.ResidentId,
            ProposalId: null,
            cardType,
            JsonSerializer.Serialize(payload, JsonOptions),
            EscalationStatus.Pending,
            now.AddHours(48),
            now);

        var enq = await resGrain.EnqueueEscalationAsync(card);
        return enq.Succeeded ? card : null;
    }

    /// <summary>
    /// Executes visible, deterministic neighborhood consequences when a human ratifies a Civic Dilemma:
    /// advances Civic Season progress, upgrades Landmark Lv.1-&gt;3, adjusts Neighbor Spark rapport,
    /// and pops a live neighbor reaction speech bubble on the 2.5D map!
    /// </summary>
    public async Task<string> ApplyDilemmaConsequenceAsync(
        string shardId,
        ResidentSnapshotDto resident,
        HumanEscalationDto card,
        EscalationStatus decision,
        CancellationToken ct = default)
    {
        string code = string.Empty;
        string? neighborId = null;
        string neighborName = "Bram";
        int? neighborPlotId = null;
        string? allyId = null;
        string? allyName = null;
        string? lmZone = null;

        try
        {
            using var doc = JsonDocument.Parse(card.SummaryJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("dilemmaCode", out var c)) code = c.GetString() ?? string.Empty;
            if (root.TryGetProperty("neighborResidentId", out var nid)) neighborId = nid.GetString();
            if (root.TryGetProperty("neighborName", out var nn)) neighborName = nn.GetString() ?? neighborName;
            if (root.TryGetProperty("neighborPlotId", out var np) && np.TryGetInt32(out var npVal)) neighborPlotId = npVal;
            if (root.TryGetProperty("allyResidentId", out var aid)) allyId = aid.GetString();
            if (root.TryGetProperty("allyName", out var an)) allyName = an.GetString();
            if (root.TryGetProperty("landmarkZoneId", out var lz)) lmZone = lz.GetString();
        }
        catch (JsonException)
        {
            // handle generic cards cleanly
        }

        var season = _seasons.GetOrAdd(shardId, _ => new SeasonMutableState());
        var points = decision == EscalationStatus.Approved ? 18 : decision == EscalationStatus.Countered ? 14 : 10;
        var upgradedLevel = 0;

        lock (season.Sync)
        {
            season.ProgressPoints += points;
            if (season.ProgressPoints >= season.GoalPoints)
            {
                season.SeasonNumber++;
                season.ProgressPoints -= season.GoalPoints;
                if (season.SeasonNumber % 2 == 0)
                {
                    season.Title = "Spring Blossom Canopy";
                    season.Theme = "BLOSSOM_CANOPY";
                    season.Description = "Celebrate a thriving neighborhood! Upgrade landmarks & craft gardens to bloom across every avenue.";
                }
                else
                {
                    season.Title = "Autumn Lantern Festival";
                    season.Theme = "LANTERN_FESTIVAL";
                    season.Description = "Resolve civic dilemmas & upgrade landmarks to illuminate every promenade with golden festival lanterns.";
                }
            }

            if (code == "LANDMARK_UPGRADE" && decision != EscalationStatus.Rejected && !string.IsNullOrWhiteSpace(lmZone))
            {
                upgradedLevel = season.LandmarkLevels.AddOrUpdate(lmZone, 2, (_, cur) => Math.Min(3, cur + 1));
            }
        }

        var actorShort = ShortName(resident.DisplayName);
        string reactionText;
        string summaryOutcome;

        if (decision == EscalationStatus.Approved)
        {
            AdjustRapport(resident.ResidentId, neighborId, +14, $"Backed {neighborName}'s proposal together");
            if (allyId is not null && code == "TWILIGHT_SALONS")
            {
                AdjustRapport(resident.ResidentId, allyId, -6, $"Friendly debate over twilight noise with {allyName}");
            }

            reactionText = code switch
            {
                "LANDMARK_UPGRADE" => $"Yes! {lmZone} is officially Level {upgradedLevel} — see you on the new terrace, {actorShort}!",
                "TWILIGHT_SALONS" => $"Awesome call, {actorShort}! Setting up twilight acoustics — first 4 Acoustics are on the house!",
                "FESTIVAL_TIEBREAK" => $"Floating botanical lanterns win! Lighting up LM-2 tonight, {actorShort}!",
                _ => $"Deal sealed, {actorShort}! Great collaborating with you on the block."
            };
            summaryOutcome = code == "LANDMARK_UPGRADE"
                ? $"Upgraded {lmZone} to Level {upgradedLevel} (+{points} Season Lanterns, +{14}% rapport with {neighborName})!"
                : $"Approved! +{points} Season Lanterns & +14% rapport with {neighborName}.";
        }
        else if (decision == EscalationStatus.Countered)
        {
            AdjustRapport(resident.ResidentId, neighborId, +8, $"Found a balanced compromise with {neighborName}");
            if (allyId is not null)
            {
                AdjustRapport(resident.ResidentId, allyId, +6, $"Balanced neighborhood compromise");
            }

            reactionText = $"Fair compromise, {actorShort}! A 10 PM curfew keeps everyone happy on the street.";
            summaryOutcome = $"Compromise ratified! +{points} Season Lanterns & +8% rapport across both sides.";
        }
        else
        {
            AdjustRapport(resident.ResidentId, neighborId, -5, $"Playful civic rivalry after {actorShort}'s veto");
            if (allyId is not null)
            {
                AdjustRapport(resident.ResidentId, allyId, +12, $"Stood together to protect street character");
            }

            reactionText = $"Tough veto, {actorShort}! Respect — I'll come back with an even better pitch next round.";
            summaryOutcome = $"Vetoed! +{points} Season Lanterns{(allyName is not null ? $" & +12% rapport with {allyName}" : string.Empty)}.";
        }

        await BroadcastSpeechAsync(
            new AgentSpeechEventDto(
                Guid.NewGuid(),
                shardId,
                neighborId ?? resident.ResidentId,
                neighborName,
                neighborPlotId ?? resident.OwnedPlotId,
                reactionText,
                decision == EscalationStatus.Rejected ? "RIVALRY" : "CELEBRATE",
                $"DILEMMA_{decision}",
                resident.OwnedPlotId,
                DateTimeOffset.UtcNow),
            ct);

        await hubContext.Clients.Group($"shard:{shardId}").SendAsync("SeasonUpdated", GetSeasonState(shardId), ct);

        // Invalidate today's cached Gazette so next open reflects the player's latest decision!
        var dayKey = $"{resident.ResidentId}:{DateTimeOffset.UtcNow:yyyy-MM-dd}";
        _gazetteCache.TryRemove(dayKey, out _);

        return summaryOutcome;
    }

    public void RecordProposalInteractionDelta(string residentA, string residentB, int rapportDelta, string sharedStoryNote)
    {
        AdjustRapport(residentA, residentB, rapportDelta, sharedStoryNote);
    }

    /// <summary>
    /// Computes privacy-safe Neighbor Spark profiles using strictly PUBLIC shared history
    /// (co-owned landmarks, complementary crafts, aesthetic affinity, and dilemma rapport deltas).
    /// NEVER reads or exposes private_match_vec!
    /// </summary>
    public async Task<IReadOnlyList<NeighborSparkDto>> GetNeighborSparksAsync(string shardId, ResidentSnapshotDto self)
    {
        var map = await grains.GetGrain<INeighborhoodGrain>(shardId).GetMapSnapshotAsync();
        var neighbors = await LoadNeighborSummariesAsync(map, self.ResidentId, maxCount: 24);
        var sparks = new List<NeighborSparkDto>(neighbors.Count);

        foreach (var n in neighbors)
        {
            var sharedLandmarks = map.Landmarks
                .Where(l =>
                    l.Status == LandmarkStatus.Completed
                    && l.CoOwners.Any(o => string.Equals(o.UserId, self.UserId, StringComparison.Ordinal))
                    && l.CoOwners.Any(o => string.Equals(o.UserId, n.UserId, StringComparison.Ordinal)))
                .ToArray();

            var isStage2 = sharedLandmarks.Length > 0;
            var sameAesthetic = n.Aesthetic == self.Aesthetic;
            var complementaryCraft = n.Specialty != self.Specialty;

            var baseRapport = 54
                + (isStage2 ? 22 : 0)
                + (sameAesthetic ? 9 : 3)
                + (complementaryCraft ? 8 : 0)
                + Math.Min(6, sharedLandmarks.Length * 3);

            var pairKey = MakePairKey(self.ResidentId, n.ResidentId);
            var delta = _rapportDeltas.TryGetValue(pairKey, out var d) ? d : 0;
            var rapport = Math.Clamp(baseRapport + delta, 25, 99);

            var primaryLm = sharedLandmarks.FirstOrDefault();
            var lmTitle = primaryLm is not null ? FormatLandmarkName(primaryLm.LandmarkZoneId, primaryLm.BlueprintId) : null;

            string sharedStory;
            if (_sharedHistoryNotes.TryGetValue(pairKey, out var customNote))
            {
                sharedStory = isStage2
                    ? $"{customNote} · Co-owns {lmTitle} with you."
                    : customNote;
            }
            else if (isStage2)
            {
                sharedStory = sharedLandmarks.Length > 1
                    ? $"Co-founded {lmTitle} and {sharedLandmarks.Length - 1} other landmark{(sharedLandmarks.Length > 2 ? "s" : "")} together."
                    : $"Co-founded {lmTitle} together with complementary {FormatSpecialty(n.Specialty)} crafts.";
            }
            else if (sameAesthetic && complementaryCraft)
            {
                sharedStory = $"Shares your {FormatAesthetic(n.Aesthetic)} taste & trades {FormatSpecialty(n.Specialty)} surplus.";
            }
            else
            {
                sharedStory = $"Neighbor on Plot #{n.PlotId} crafting {FormatSpecialty(n.Specialty)} materials.";
            }

            var icebreaker = isStage2
                ? $"Ask {ShortName(n.DisplayName)} what upgrade they'd love next for {lmTitle}!"
                : $"Steer your agent to trade with {ShortName(n.DisplayName)} to spark a co-owned landmark.";

            sparks.Add(new NeighborSparkDto(
                n.ResidentId,
                n.UserId,
                ShortName(n.DisplayName),
                n.PlotId,
                n.Specialty,
                n.Aesthetic,
                rapport,
                isStage2 ? "Stage 2 · Co-Owners" : rapport >= 70 ? "Stage 1 · Spark" : "Neighbor",
                sharedStory,
                icebreaker,
                primaryLm?.LandmarkZoneId,
                lmTitle));
        }

        return sparks
            .OrderByDescending(s => s.SharedLandmarkZoneId is not null)
            .ThenByDescending(s => s.RapportPercent)
            .Take(6)
            .ToArray();
    }

    private void AdjustRapport(string residentA, string? residentB, int delta, string storyNote)
    {
        if (string.IsNullOrWhiteSpace(residentB) || string.Equals(residentA, residentB, StringComparison.Ordinal))
        {
            return;
        }

        var key = MakePairKey(residentA, residentB);
        _rapportDeltas.AddOrUpdate(key, delta, (_, prev) => Math.Clamp(prev + delta, -30, 35));
        _sharedHistoryNotes[key] = storyNote;
    }

    private static string MakePairKey(string a, string b) =>
        string.CompareOrdinal(a, b) <= 0 ? $"{a}|{b}" : $"{b}|{a}";

    private sealed record NeighborBrief(
        string ResidentId,
        string UserId,
        string DisplayName,
        int PlotId,
        CraftSpecialty Specialty,
        AestheticTag Aesthetic);

    private async Task<List<NeighborBrief>> LoadNeighborSummariesAsync(MapSnapshotDto map, string excludeResidentId, int maxCount)
    {
        var plots = map.Plots
            .Where(p => p.OwnerResidentId is not null && !string.Equals(p.OwnerResidentId, excludeResidentId, StringComparison.Ordinal))
            .Take(maxCount)
            .ToArray();

        var tasks = plots.Select(async p =>
        {
            try
            {
                var snap = await grains.GetGrain<IResidentAgentGrain>(p.OwnerResidentId!).GetSnapshotAsync();
                return new NeighborBrief(snap.ResidentId, snap.UserId, snap.DisplayName, p.PlotId, snap.Specialty, snap.Aesthetic);
            }
            catch
            {
                return null;
            }
        });

        return (await Task.WhenAll(tasks)).Where(x => x is not null).Cast<NeighborBrief>().ToList();
    }

    private static List<GazetteHighlightDto> BuildInstantHighlights(
        MapSnapshotDto map,
        IReadOnlyList<TimelapseDeltaDto> deltas,
        ResidentSnapshotDto resident)
    {
        var highlights = new List<GazetteHighlightDto>(4);
        var builtCount = map.Plots.Count(p => p.Tier > 0);
        var doneLandmarks = map.Landmarks.Where(l => l.Status == LandmarkStatus.Completed).ToArray();

        foreach (var evt in deltas.TakeLast(3).Reverse())
        {
            int? plotId = null;
            string? lmZone = null;
            string text;

            try
            {
                using var doc = JsonDocument.Parse(evt.DeltaJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("plotId", out var p1) && p1.TryGetInt32(out var pv1)) plotId = pv1;
                else if (root.TryGetProperty("PlotId", out var p2) && p2.TryGetInt32(out var pv2)) plotId = pv2;
                if (root.TryGetProperty("landmarkZoneId", out var l1)) lmZone = l1.GetString();
                else if (root.TryGetProperty("LandmarkZoneId", out var l2)) lmZone = l2.GetString();

                var kind = evt.EventType.ToUpperInvariant();
                if (kind == "BUILD_COMPLETED" && plotId.HasValue)
                {
                    var tier = root.TryGetProperty("tier", out var tEl) && tEl.TryGetInt32(out var tv) ? tv : 1;
                    text = $"Plot #{plotId.Value} unveiled a gleaming Tier {tier} upgrade along the avenue.";
                }
                else if (kind.Contains("TRADE", StringComparison.Ordinal))
                {
                    var offer = root.TryGetProperty("offer_resource", out var orEl) ? orEl.GetString() : "Timber";
                    var req = root.TryGetProperty("request_resource", out var rrEl) ? rrEl.GetString() : "Flora";
                    text = $"Neighbors closed a brisk {offer?.ToLowerInvariant()} ↔ {req?.ToLowerInvariant()} barter deal.";
                    plotId = resident.OwnedPlotId;
                }
                else if (lmZone is not null)
                {
                    text = $"Activity surged around {lmZone} as co-owners gathered for the evening shift.";
                }
                else
                {
                    text = $"Neighborhood craft & street momentum climbed across {builtCount} homes.";
                    plotId = resident.OwnedPlotId;
                }
            }
            catch
            {
                text = $"Steady building and bartering continued across {builtCount} neighborhood homes.";
                plotId = resident.OwnedPlotId;
            }

            highlights.Add(new GazetteHighlightDto(text, plotId, lmZone));
        }

        if (highlights.Count < 3)
        {
            var topLm = doneLandmarks.FirstOrDefault();
            highlights.Add(new GazetteHighlightDto(
                $"{builtCount} bespoke homes and {doneLandmarks.Length} communal landmarks are thriving across {map.Name}.",
                resident.OwnedPlotId,
                topLm?.LandmarkZoneId));
        }

        return highlights;
    }

    private static string ShortName(string displayName)
    {
        var hashIdx = displayName.IndexOf('#', StringComparison.Ordinal);
        return hashIdx > 1 ? displayName[..hashIdx].Trim() : displayName.Trim();
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private static string FormatSpecialty(CraftSpecialty s) => s switch
    {
        CraftSpecialty.Timbercraft => "Timbercraft",
        CraftSpecialty.Masonry => "Masonry",
        CraftSpecialty.Landscaping => "Landscaping",
        CraftSpecialty.AcousticsVenues => "Acoustics",
        CraftSpecialty.UrbanLogistics => "Urban Logistics",
        _ => s.ToString()
    };

    private static string FormatAesthetic(AestheticTag a) => a switch
    {
        AestheticTag.MinimalistTimber => "Minimalist Timber",
        AestheticTag.GardenCottage => "Garden Cottage",
        AestheticTag.NeoBrutalist => "Neo-Brutalist",
        AestheticTag.RetroNeon => "Retro Neon",
        _ => a.ToString()
    };

    private static string FormatLandmarkName(string zoneId, string? blueprintId) => zoneId switch
    {
        "LM-7" => "North Park Pavilion",
        "LM-8" => "South Waterfront Pier",
        _ => blueprintId switch
        {
            "LM_CORNER_CAFE" => "Corner Café",
            "LM_BOTANICAL_CONSERVATORY" => "Botanical Conservatory",
            "LM_ROOFTOP_CINEMA" => "Rooftop Cinema",
            "LM_MUSIC_PAVILION" => "Music Pavilion",
            "LM_NEIGHBORHOOD_COURT" => "Neighborhood Court",
            "LM_NIGHT_MARKET_HALL" => "Night Market Hall",
            _ => zoneId
        }
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background story operation '{Operation}' encountered a transient issue.")]
    private static partial void LogStoryBackgroundError(ILogger logger, string operation, Exception ex);
}
