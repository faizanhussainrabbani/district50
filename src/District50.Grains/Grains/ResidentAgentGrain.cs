using System.Text.Json;
using District50.Contracts;
using District50.Contracts.Actions;
using District50.Contracts.Grains;
using District50.Contracts.Inference;
using District50.Contracts.Models;
using District50.Domain.Clock;
using District50.Domain.Economy;
using District50.Domain.Rules;
using District50.Grains.Notifications;
using District50.Grains.Persistence;
using District50.Grains.Security;
using District50.Grains.Vectors;
using Microsoft.Extensions.Logging;
using Orleans;

namespace District50.Grains.Grains;

internal sealed class ResidentAgentGrain(
    IDistrict50Repository repository,
    Tier2WriteBehindChannel tier2Channel,
    ISimulationClock clock,
    InferenceOptions inferenceOptions,
    NeighborhoodOptions neighborhoodOptions,
    IUserNotificationSink notifications,
    ILogger<ResidentAgentGrain> logger) : Grain, IResidentAgentGrain
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ResidentMemoryRingBuffer _memories = new(ShardKeys.HotMemoryCacheCapacity);
    private readonly List<HumanDirectiveDto> _directives = [];
    private readonly Dictionary<Guid, HumanEscalationDto> _escalations = [];
    private readonly Dictionary<Guid, IReadOnlyList<ResourceAmount>> _activeEscrows = [];

    private ResidentSnapshotDto? _snapshot;
    private ResidentPrivateVectors _vectors = new(new float[ShardKeys.EmbeddingDimensions], new float[ShardKeys.EmbeddingDimensions]);
    private ResourceLedger _ledger = ResourceLedger.CreateWithWelcomeKit(CraftSpecialty.Timbercraft);
    private SubscriptionTier _subscriptionTier = SubscriptionTier.Free;
    private int _highestWarningDaySent;
    private int _outgoingProposalsToday;
    private int _recapsRunToday;
    private DateOnly _lastQuotaResetRealDayUtc;
    private Guid? _pendingDeliberationRequestId;
    private int _reservedDeliberationCp;
    private int _deliberationRetryCount;
    private string _lastTriggerReason = string.Empty;
    private string _lastDynamicContext = string.Empty;
    private IGrainTimer? _deliberationWatchdog;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var residentId = this.GetPrimaryKeyString();
        var stored = await repository.GetResidentAsync(residentId, cancellationToken);
        if (stored is not null)
        {
            _snapshot = stored.Snapshot;
            _vectors = stored.Vectors;
            _subscriptionTier = stored.SubscriptionTier;
            _highestWarningDaySent = stored.HighestWarningDaySent;
            _outgoingProposalsToday = stored.OutgoingProposalsToday;
            _recapsRunToday = stored.RecapsRunToday;
            _lastQuotaResetRealDayUtc = stored.LastQuotaResetRealDayUtc
                ?? GetQuotaDay(clock.RealWallClockUtc, neighborhoodOptions.CpRefillUtcHour);

            _activeEscrows.Clear();
            foreach (var (pid, bundle) in stored.ActiveProposalEscrows)
            {
                _activeEscrows[pid] = bundle;
            }

            _ledger = ResourceLedger.FromBalances(stored.Snapshot.Inventory, _activeEscrows);

            _directives.Clear();
            _directives.AddRange(stored.Snapshot.ActiveDirectives);

            _escalations.Clear();
            foreach (var esc in await repository.GetPendingEscalationsAsync(residentId, cancellationToken))
            {
                _escalations[esc.EscalationId] = esc;
            }

            var recentMemories = await repository.GetRecentMemoriesAsync(residentId, ShardKeys.HotMemoryCacheCapacity, cancellationToken);
            _memories.Hydrate(recentMemories);
        }

        await base.OnActivateAsync(cancellationToken);
    }

    public Task<ResidentSnapshotDto> GetSnapshotAsync()
    {
        if (_snapshot is null)
        {
            throw new InvalidOperationException($"Resident '{this.GetPrimaryKeyString()}' has not been initialized.");
        }

        return Task.FromResult(_snapshot);
    }

    public Task<IReadOnlyList<HumanEscalationDto>> GetPendingEscalationsAsync() =>
        Task.FromResult<IReadOnlyList<HumanEscalationDto>>(
            _escalations.Values.Where(e => e.Status == EscalationStatus.Pending).OrderBy(e => e.ExpiresAt).ToArray());

    public async Task<CommandResult> InitializeAsync(
        string userId,
        string shardId,
        int plotId,
        string displayName,
        CraftSpecialty specialty,
        AestheticTag aesthetic,
        string initialStandingOrder,
        string? behavioralSeedSummary = null)
    {
        if (_snapshot is not null)
        {
            return CommandResult.Fail("ALREADY_INITIALIZED", $"Resident '{this.GetPrimaryKeyString()}' is already initialized.");
        }

        await repository.EnsureUserAsync(userId, "local", _subscriptionTier);

        var pool = GrainFactory.GetGrain<IInferencePoolGrain>(0);
        var tasteVec = await pool.ComputeEmbeddingAsync($"{aesthetic} {specialty} {initialStandingOrder}", EmbeddingKind.Document);
        // Raw behavioralSeedSummary is vectorized strictly into server-only private_match_vec and immediately discarded (FR-01, FR-04).
        var privateSeed = string.IsNullOrWhiteSpace(behavioralSeedSummary)
            ? $"private:{userId}:{aesthetic}"
            : $"private:{aesthetic}:{behavioralSeedSummary}";
        var privateVec = await pool.ComputeEmbeddingAsync(privateSeed, EmbeddingKind.Document);
        _vectors = new ResidentPrivateVectors(tasteVec, privateVec);

        _ledger = ResourceLedger.CreateWithWelcomeKit(specialty);
        _directives.Clear();

        var sanitizedOrder = DirectiveSanitizer.SanitizeDirective(initialStandingOrder);
        if (!string.IsNullOrWhiteSpace(sanitizedOrder))
        {
            var standingDirective = new HumanDirectiveDto(Guid.NewGuid(), DirectiveKind.StandingOrder, sanitizedOrder, clock.CurrentUtc);
            _directives.Add(standingDirective);
        }

        _lastQuotaResetRealDayUtc = GetQuotaDay(clock.RealWallClockUtc, neighborhoodOptions.CpRefillUtcHour);
        _snapshot = new ResidentSnapshotDto(
            this.GetPrimaryKeyString(),
            userId,
            shardId,
            plotId,
            DirectiveSanitizer.FilterPublicText(displayName, 48),
            specialty,
            aesthetic,
            ShardKeys.MaxCivicEnergy,
            DirectivesUsedToday: 0,
            ResidentStatus.Active,
            AgentActivityStatus.Idle,
            StateVersion: 1,
            clock.RealWallClockUtc,
            _ledger.ToBalanceDtos(),
            _directives.ToArray());

        await PersistTier1StateAsync();
        foreach (var dir in _directives)
        {
            await repository.SaveDirectiveAsync(shardId, _snapshot.ResidentId, dir);
        }

        return CommandResult.Ok();
    }

    public async Task<CommandResult> RecordHumanCheckinAsync()
    {
        if (_snapshot is null)
        {
            return CommandResult.Fail("NOT_INITIALIZED", "Resident is not initialized.");
        }

        var reactivatedStatus = _snapshot.Status == ResidentStatus.VacationMode ? ResidentStatus.Active : _snapshot.Status;
        var reactivatedActivity = _snapshot.ActivityStatus == AgentActivityStatus.Vacation ? AgentActivityStatus.Idle : _snapshot.ActivityStatus;
        _highestWarningDaySent = 0;

        _snapshot = _snapshot with
        {
            Status = reactivatedStatus,
            ActivityStatus = reactivatedActivity,
            LastHumanCheckinAt = clock.RealWallClockUtc,
            StateVersion = _snapshot.StateVersion + 1
        };

        await PersistTier1StateAsync();
        return CommandResult.Ok();
    }

    public async Task<CommandResult> SubmitHumanDirectiveAsync(string rawDirectiveText, DirectiveKind kind)
    {
        if (_snapshot is null)
        {
            return CommandResult.Fail("NOT_INITIALIZED", "Resident is not initialized.");
        }

        if (kind == DirectiveKind.DailySteering && !CivicEnergyPolicy.CanSubmitHumanDirective(_snapshot.DirectivesUsedToday))
        {
            return CommandResult.Fail("DIRECTIVE_LIMIT_REACHED", $"Daily human steering limit ({ShardKeys.MaxDailyDirectives}/24h) reached.");
        }

        var sanitized = DirectiveSanitizer.SanitizeDirective(rawDirectiveText);
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return CommandResult.Fail("EMPTY_DIRECTIVE", "Directive text cannot be empty after sanitization.");
        }

        var directive = new HumanDirectiveDto(Guid.NewGuid(), kind, sanitized, clock.CurrentUtc);
        _directives.Add(directive);

        var nextUsed = kind == DirectiveKind.DailySteering
            ? _snapshot.DirectivesUsedToday + 1
            : _snapshot.DirectivesUsedToday;

        _snapshot = _snapshot with
        {
            DirectivesUsedToday = nextUsed,
            LastHumanCheckinAt = clock.RealWallClockUtc,
            ActiveDirectives = _directives.ToArray(),
            StateVersion = _snapshot.StateVersion + 1
        };

        // Tier-1 synchronous write-through (NFR-01, NFR-05)
        await repository.SaveDirectiveAsync(_snapshot.ShardId, _snapshot.ResidentId, directive);
        await PersistTier1StateAsync();
        return CommandResult.Ok();
    }

    public async Task<CommandResult> ResolveEscalationAsync(Guid escalationId, EscalationStatus decision, string? resolutionJson = null)
    {
        if (_snapshot is null)
        {
            return CommandResult.Fail("NOT_INITIALIZED", "Resident is not initialized.");
        }

        if (!_escalations.TryGetValue(escalationId, out var existing) || existing.Status != EscalationStatus.Pending)
        {
            return CommandResult.Fail("ESCALATION_NOT_FOUND", $"Pending escalation '{escalationId}' not found.");
        }

        var updated = existing with { Status = decision };
        _escalations[escalationId] = updated;
        await repository.SaveEscalationAsync(updated, resolutionJson);

        // NOTE (ADR-001): Do NOT await IProposalGrain.RecordHumanRatificationAsync from inside IResidentAgentGrain,
        // because IProposalGrain calls back into IResidentAgentGrain.CommitEscrowAsync / RefundEscrowAsync.
        // Proposal ratification is orchestrated top-down before calling ResolveEscalationAsync.

        _snapshot = _snapshot with
        {
            LastHumanCheckinAt = clock.RealWallClockUtc,
            StateVersion = _snapshot.StateVersion + 1
        };
        await PersistTier1StateAsync();
        return CommandResult.Ok();
    }

    public async Task<CommandResult> EnqueueEscalationAsync(HumanEscalationDto escalation)
    {
        ArgumentNullException.ThrowIfNull(escalation);
        if (_snapshot is null)
        {
            return CommandResult.Fail("NOT_INITIALIZED", "Resident is not initialized.");
        }

        _escalations[escalation.EscalationId] = escalation;
        await repository.SaveEscalationAsync(escalation);

        var (notifTitle, notifBody) = ExtractEscalationNotificationCopy(escalation);
        await notifications.EmitAsync(new UserNotificationDto(
            Guid.NewGuid(),
            _snapshot.UserId,
            _snapshot.ShardId,
            NotificationKind.DecisionCardPending,
            notifTitle,
            notifBody,
            IsRead: false,
            clock.RealWallClockUtc));

        return CommandResult.Ok();
    }

    public async Task<int> DismissProposalEscalationAsync(Guid proposalId, EscalationStatus finalStatus)
    {
        if (_snapshot is null || proposalId == Guid.Empty)
        {
            return 0;
        }

        var dismissed = 0;
        foreach (var esc in _escalations.Values.Where(e => e.Status == EscalationStatus.Pending && e.ProposalId == proposalId).ToArray())
        {
            var updated = esc with { Status = finalStatus };
            _escalations[esc.EscalationId] = updated;
            await repository.SaveEscalationAsync(updated);
            dismissed++;
        }

        return dismissed;
    }

    /// <summary>
    /// Non-blocking deliberation dispatch (ADR-001, NFR-01).
    /// Returns immediately (&lt; 2 ms) after enqueuing into IInferencePoolGrain; never awaits LLM decoding.
    /// </summary>
    public async Task<CommandResult> TriggerDeliberationAsync(string triggerReason)
    {
        if (_snapshot is null)
        {
            return CommandResult.Fail("NOT_INITIALIZED", "Resident is not initialized.");
        }

        if (_snapshot.Status != ResidentStatus.Active)
        {
            return CommandResult.Fail("RESIDENT_NOT_ACTIVE", $"Cannot deliberate while status is {_snapshot.Status}.");
        }

        if (_snapshot.ActivityStatus == AgentActivityStatus.Deliberating)
        {
            return CommandResult.Fail("ALREADY_DELIBERATING", "Deliberation is already in flight.");
        }

        if (_snapshot.CivicEnergy < 1)
        {
            return CommandResult.Fail("INSUFFICIENT_CIVIC_ENERGY", "Resident has 0 Civic Energy remaining today.");
        }

        var requestId = Guid.NewGuid();
        var nextVersion = _snapshot.StateVersion + 1;
        _pendingDeliberationRequestId = requestId;
        _reservedDeliberationCp = 1;
        _deliberationRetryCount = 0;
        _lastTriggerReason = triggerReason;

        _snapshot = _snapshot with
        {
            CivicEnergy = _snapshot.CivicEnergy - 1,
            ActivityStatus = AgentActivityStatus.Deliberating,
            StateVersion = nextVersion
        };

        // Top-5 hot SIMD memory context assembly (< 0.5 ms in-RAM; private_match_vec NEVER included!)
        var topMemories = _memories.SearchTopK(_vectors.TasteVec, k: 5);
        var directivesBlock = string.Join("\n", _directives.TakeLast(4).Select(d => DirectiveSanitizer.WrapDirectiveForPrompt(d.DirectiveId, d.SanitizedText)));
        var memoriesBlock = string.Join("\n", topMemories.Select(m => $"- {m.Memory.SummaryText}"));
        var inventorySummary = string.Join(", ", _snapshot.Inventory.Select(i => $"{i.Resource}={i.AvailableQty}(escrow:{i.EscrowedQty})"));
        var dynamicContext = $"Resident={_snapshot.DisplayName}; ResidentId={_snapshot.ResidentId}; OwnedPlotId={_snapshot.OwnedPlotId}; Specialty={_snapshot.Specialty}; Aesthetic={_snapshot.Aesthetic}; CP={_snapshot.CivicEnergy + 1}; Trigger={triggerReason}\nInventory: {inventorySummary}\nMemories:\n{memoriesBlock}\nDirectives:\n{directivesBlock}";
        _lastDynamicContext = dynamicContext;

        var request = new DeliberationRequestDto(
            requestId,
            _snapshot.ShardId,
            _snapshot.ResidentId,
            nextVersion,
            triggerReason,
            dynamicContext);

        // Arm 15-second GPU outage watchdog (ADR-001)
        _deliberationWatchdog?.Dispose();
        var timeout = TimeSpan.FromSeconds(Math.Max(1, inferenceOptions.DeliberationTimeoutSeconds));
        _deliberationWatchdog = this.RegisterGrainTimer(
            OnDeliberationWatchdogTimeoutAsync,
            requestId,
            new GrainTimerCreationOptions { DueTime = timeout, Period = Timeout.InfiniteTimeSpan });

        var pool = GrainFactory.GetGrain<IInferencePoolGrain>(0);
        var enqueueResult = await pool.EnqueueDeliberationAsync(request);
        if (!enqueueResult.Succeeded)
        {
            // Immediate clean rollback if bounded queue is saturated
            CancelDeliberationAndRefundCp();
            return enqueueResult;
        }

        return CommandResult.Ok();
    }

    public async Task ApplyDeliberationResultAsync(long expectedStateVersion, DeliberationResultDto result)
    {
        if (_snapshot is null)
        {
            return;
        }

        if (_pendingDeliberationRequestId != result.RequestId || _snapshot.StateVersion != expectedStateVersion)
        {
            // Stale or already timed-out callback — ignore cleanly without corrupting state
            GrainsLog.StaleDeliberationIgnored(logger, result.RequestId, _snapshot.ResidentId);
            return;
        }

        _deliberationWatchdog?.Dispose();
        _deliberationWatchdog = null;
        _pendingDeliberationRequestId = null;

        if (!result.Succeeded || result.Decision is null)
        {
            // Clean fault recovery: refund provisionally reserved CP and fall back to deterministic IDLE_SCOUT
            var refundedCp = Math.Min(ShardKeys.MaxCivicEnergy, _snapshot.CivicEnergy + _reservedDeliberationCp);
            _reservedDeliberationCp = 0;
            _snapshot = _snapshot with
            {
                CivicEnergy = refundedCp,
                ActivityStatus = AgentActivityStatus.Idle,
                StateVersion = _snapshot.StateVersion + 1
            };

            await RecordMemoryAsync("DELIBERATION_FALLBACK", $"Fallback IDLE_SCOUT ({result.FailureReason ?? "UNKNOWN"}).", 0.2f);
            await PersistTier1StateAsync();
            return;
        }

        // Validate against authoritative domain rules (restoring reserved CP temporarily for ActionValidationGate)
        var validationActor = _snapshot with { CivicEnergy = _snapshot.CivicEnergy + _reservedDeliberationCp };
        var neighborhood = GrainFactory.GetGrain<INeighborhoodGrain>(_snapshot.ShardId);
        var map = await neighborhood.GetMapSnapshotAsync();

        var context = new ActionValidationContext(
            validationActor,
            _ledger,
            _outgoingProposalsToday,
            map.Plots.ToDictionary(p => p.PlotId),
            map.Roads.ToDictionary(r => r.RoadSegmentId, StringComparer.Ordinal),
            map.Landmarks.ToDictionary(l => l.LandmarkZoneId, StringComparer.Ordinal),
            map.ActiveCovenants,
            new Dictionary<string, NeighborSummary>(StringComparer.Ordinal),
            new Dictionary<Guid, ProposalSnapshotDto>());

        var validation = ActionValidationGate.Validate(result.Decision, context);
        if (!validation.IsValid)
        {
            GrainsLog.AiActionRejected(logger, _snapshot.ResidentId, validation.ErrorCode, validation.Reason);

            // ADR-003: Allow at most 1 automatic retry with structured validation feedback before burning 1 CP
            if (_deliberationRetryCount < CivicEnergyPolicy.MaxValidationRetries)
            {
                _deliberationRetryCount++;
                var retryRequestId = Guid.NewGuid();
                var retryVersion = _snapshot.StateVersion + 1;
                _pendingDeliberationRequestId = retryRequestId;
                _snapshot = _snapshot with { StateVersion = retryVersion };

                var feedback = $"REJECTED ({validation.ErrorCode}): {validation.Reason} Choose a different valid action.";
                var retryRequest = new DeliberationRequestDto(
                    retryRequestId,
                    _snapshot.ShardId,
                    _snapshot.ResidentId,
                    retryVersion,
                    _lastTriggerReason,
                    _lastDynamicContext,
                    feedback);

                var timeout = TimeSpan.FromSeconds(Math.Max(1, inferenceOptions.DeliberationTimeoutSeconds));
                _deliberationWatchdog = this.RegisterGrainTimer(
                    OnDeliberationWatchdogTimeoutAsync,
                    retryRequestId,
                    new GrainTimerCreationOptions { DueTime = timeout, Period = Timeout.InfiniteTimeSpan });

                var pool = GrainFactory.GetGrain<IInferencePoolGrain>(0);
                var enqueueRetry = await pool.EnqueueDeliberationAsync(retryRequest);
                if (enqueueRetry.Succeeded)
                {
                    return;
                }
            }

            // Second failure (or queue saturation on retry): burn 1 CP (already reserved) and fall back to IDLE_SCOUT
            _reservedDeliberationCp = 0;
            _deliberationRetryCount = 0;
            _pendingDeliberationRequestId = null;
            _snapshot = _snapshot with
            {
                ActivityStatus = AgentActivityStatus.Idle,
                StateVersion = _snapshot.StateVersion + 1
            };

            await RecordMemoryAsync("VALIDATION_REJECTED", $"Action rejected ({validation.ErrorCode}); fell back to scout.", 0.3f);
            await PersistTier1StateAsync();
            return;
        }

        _deliberationRetryCount = 0;

        // Deduct any extra CP (e.g. 2-CP civic actions beyond the 1 CP already reserved)
        var extraCp = Math.Max(0, validation.CivicEnergyCost - _reservedDeliberationCp);
        _reservedDeliberationCp = 0;
        var finalCp = Math.Max(0, _snapshot.CivicEnergy - extraCp);

        await ExecuteValidatedActionAsync(result.Decision);

        _snapshot = _snapshot with
        {
            CivicEnergy = finalCp,
            ActivityStatus = AgentActivityStatus.Idle,
            Inventory = _ledger.ToBalanceDtos(),
            StateVersion = _snapshot.StateVersion + 1
        };

        var filteredThought = DirectiveSanitizer.FilterPublicText(result.Decision.PublicThought, 120);
        await RecordMemoryAsync(result.Decision.Action.ActionKind.ToString(), $"{result.Decision.IntentSummary} | {filteredThought}", 0.6f);
        await PersistTier1StateAsync();
    }

    public async Task<CommandResult> ReserveResourcesAsync(Guid proposalId, IReadOnlyList<ResourceAmount> bundle)
    {
        if (_snapshot is null)
        {
            return CommandResult.Fail("NOT_INITIALIZED", "Resident is not initialized.");
        }

        var result = _ledger.ReserveForProposal(proposalId, bundle);
        if (!result.Succeeded)
        {
            return result;
        }

        _activeEscrows[proposalId] = bundle.ToArray();
        _snapshot = _snapshot with
        {
            Inventory = _ledger.ToBalanceDtos(),
            StateVersion = _snapshot.StateVersion + 1
        };

        // Tier-1 synchronous write-through (NFR-04, NFR-05)
        await PersistTier1StateAsync();
        return CommandResult.Ok();
    }

    public async Task<CommandResult> CommitEscrowAsync(Guid proposalId, IReadOnlyList<ResourceAmount>? incomingBundle = null)
    {
        if (_snapshot is null)
        {
            return CommandResult.Fail("NOT_INITIALIZED", "Resident is not initialized.");
        }

        var result = _ledger.CommitEscrow(proposalId, incomingBundle);
        if (!result.Succeeded)
        {
            return result;
        }

        _activeEscrows.Remove(proposalId);
        _snapshot = _snapshot with
        {
            Inventory = _ledger.ToBalanceDtos(),
            StateVersion = _snapshot.StateVersion + 1
        };

        await PersistTier1StateAsync();
        return CommandResult.Ok();
    }

    public async Task<CommandResult> RefundEscrowAsync(Guid proposalId)
    {
        if (_snapshot is null)
        {
            return CommandResult.Fail("NOT_INITIALIZED", "Resident is not initialized.");
        }

        if (!_ledger.RefundEscrow(proposalId))
        {
            return CommandResult.Ok("Already refunded.");
        }

        _activeEscrows.Remove(proposalId);
        _snapshot = _snapshot with
        {
            Inventory = _ledger.ToBalanceDtos(),
            StateVersion = _snapshot.StateVersion + 1
        };

        await PersistTier1StateAsync();
        return CommandResult.Ok();
    }

    public async Task OnShardTickAsync(long tickNumber, bool isDayRollover)
    {
        if (_snapshot is null || _snapshot.Status == ResidentStatus.Archived)
        {
            return;
        }

        var dirty = false;

        // 1. Passive resource production every 4 ticks (+1 own material when Active)
        if (tickNumber > 0 && tickNumber % SimulationTimeConstants.TicksPerProductionCycle == 0)
        {
            var added = _ledger.ApplyPassiveProduction(_snapshot.Specialty, _snapshot.Status);
            if (added > 0)
            {
                dirty = true;
            }
        }

        // 1b. Expire elapsed non-proposal human escalations cleanly so stale cards do not linger.
        //     Proposal-linked escalations are expired atomically by NeighborhoodGrain step 4 alongside escrow refunds,
        //     preventing wall-clock vs tick-clock drift from hiding cards while escrows remain locked.
        var nowSimUtc = clock.CurrentUtc;
        var nowRealUtcForExpiry = clock.RealWallClockUtc;
        foreach (var esc in _escalations.Values.Where(e => e.Status == EscalationStatus.Pending && !e.ProposalId.HasValue).ToArray())
        {
            var referenceUtc = clock is VirtualSimulationClock ? nowSimUtc : nowRealUtcForExpiry;
            if (referenceUtc >= esc.ExpiresAt)
            {
                var expiredEsc = esc with { Status = EscalationStatus.Expired };
                _escalations[esc.EscalationId] = expiredEsc;
                await repository.SaveEscalationAsync(expiredEsc);
            }
        }

        // 2. Real-time wall-clock UTC quota rollover (strictly decoupled from accelerated 24-min world tempo!):
        //    - Guarantees NFR-07 hard cost firewall (<= 14 inferences/resident/real 24h) even at 60x world speed
        //    - Supports configurable CpRefillUtcHour (B5) so daily refill aligns with playtester wake-up time
        //    - Optional dev-only Wave 0 dry-run flag DevRefillCpPerInGameDay refills CP/directives on in-game day rollover
        //      WITHOUT accelerating FR-11 real-calendar-day inactivity reclamation!
        var currentRealUtc = clock.RealWallClockUtc;
        var currentRealQuotaDay = GetQuotaDay(currentRealUtc, neighborhoodOptions.CpRefillUtcHour);
        var isRealDayRollover = currentRealQuotaDay > _lastQuotaResetRealDayUtc;
        var isVirtualOrRealDayRollover = isRealDayRollover || (isDayRollover && clock is VirtualSimulationClock);
        var shouldRefillDailyQuota = isVirtualOrRealDayRollover || (isDayRollover && neighborhoodOptions.DevRefillCpPerInGameDay);

        if (shouldRefillDailyQuota)
        {
            if (isRealDayRollover)
            {
                _lastQuotaResetRealDayUtc = currentRealQuotaDay;
            }

            _outgoingProposalsToday = 0;
            _recapsRunToday = 0;

            var refilledCp = CivicEnergyPolicy.RefillDaily(_snapshot.CivicEnergy);
            _snapshot = _snapshot with
            {
                CivicEnergy = refilledCp,
                DirectivesUsedToday = 0
            };
            dirty = true;
        }

        if (isVirtualOrRealDayRollover)
        {
            var inactivity = InactivityLifecyclePolicy.Evaluate(
                _snapshot.Status,
                _subscriptionTier,
                _snapshot.LastHumanCheckinAt,
                currentRealUtc,
                _highestWarningDaySent);

            switch (inactivity.Action)
            {
                case InactivityAction.SendWarningDay10:
                    _highestWarningDaySent = InactivityLifecyclePolicy.Warning1DayThreshold;
                    await notifications.EmitAsync(new UserNotificationDto(
                        Guid.NewGuid(),
                        _snapshot.UserId,
                        _snapshot.ShardId,
                        NotificationKind.InactivityWarningDay10,
                        "Your neighbors miss you (Day 10 Check-in)",
                        $"Plot #{_snapshot.OwnedPlotId} has been quiet for 10 real days. Check in within 4 days before entering Vacation Mode.",
                        IsRead: false,
                        currentRealUtc));
                    break;

                case InactivityAction.TransitionToVacationModeDay14:
                    _highestWarningDaySent = InactivityLifecyclePolicy.VacationModeDayThreshold;
                    var refunded = _ledger.RefundAllEscrows();
                    foreach (var pid in refunded)
                    {
                        _activeEscrows.Remove(pid);
                    }

                    _snapshot = _snapshot with
                    {
                        Status = ResidentStatus.VacationMode,
                        ActivityStatus = AgentActivityStatus.Vacation
                    };
                    await notifications.EmitAsync(new UserNotificationDto(
                        Guid.NewGuid(),
                        _snapshot.UserId,
                        _snapshot.ShardId,
                        NotificationKind.VacationModeDay14,
                        "Vacation Mode Enabled (Day 14)",
                        $"Plot #{_snapshot.OwnedPlotId} entered Vacation Mode. Passive production is paused and open escrows were refunded. Check in before Day {inactivity.ReclamationThresholdDays} to keep your seat.",
                        IsRead: false,
                        currentRealUtc));
                    break;

                case InactivityAction.SendFinalWarningDay19:
                    _highestWarningDaySent = inactivity.ReclamationThresholdDays - 2;
                    await notifications.EmitAsync(new UserNotificationDto(
                        Guid.NewGuid(),
                        _snapshot.UserId,
                        _snapshot.ShardId,
                        NotificationKind.FinalWarningDay19,
                        $"Final 48h Reclamation Notice (Day {inactivity.ReclamationThresholdDays - 2})",
                        $"Check in within 48 hours or Plot #{_snapshot.OwnedPlotId} will be archived to the Neighborhood Museum and offered to Waitlist #1.",
                        IsRead: false,
                        currentRealUtc));
                    break;

                case InactivityAction.ArchiveAndReclaim:
                    await ExecuteReclamationAsync(tickNumber);
                    return;
            }
        }

        if (dirty)
        {
            _snapshot = _snapshot with
            {
                Inventory = _ledger.ToBalanceDtos(),
                StateVersion = _snapshot.StateVersion + 1
            };
            await PersistTier1StateAsync();
        }
    }

    public async Task<CommandResult> SpendCivicEnergyAsync(int amount, string reason)
    {
        if (_snapshot is null)
        {
            return CommandResult.Fail("NOT_INITIALIZED", "Resident is not initialized.");
        }

        if (amount <= 0)
        {
            return CommandResult.Fail("INVALID_CP_AMOUNT", "Civic Energy spend must be positive.");
        }

        if (_snapshot.Status != ResidentStatus.Active)
        {
            return CommandResult.Fail("RESIDENT_NOT_ACTIVE", $"Cannot spend Civic Energy while status is {_snapshot.Status}.");
        }

        if (_snapshot.CivicEnergy < amount)
        {
            return CommandResult.Fail("INSUFFICIENT_CIVIC_ENERGY", $"Insufficient Civic Energy ({_snapshot.CivicEnergy} remaining; refills on real UTC day rollover per NFR-07).");
        }

        _snapshot = _snapshot with
        {
            CivicEnergy = _snapshot.CivicEnergy - amount,
            StateVersion = _snapshot.StateVersion + 1
        };

        await PersistTier1StateAsync();
        if (!string.IsNullOrWhiteSpace(reason))
        {
            await RecordMemoryAsync("AGENT_TURN", reason, 0.45f);
        }

        return CommandResult.Ok();
    }

    private async Task ExecuteValidatedActionAsync(AgentDecisionEnvelope decision)
    {
        if (_snapshot is null)
        {
            return;
        }

        switch (decision.Action)
        {
            case StartBuildAction build:
                if (BlueprintCatalog.TryGetResidential(build.BlueprintId, out var bp) && bp is not null)
                {
                    var plotGrain = GrainFactory.GetGrain<IPlotGrain>(ShardKeys.PlotKey(_snapshot.ShardId, build.TargetPlotId));
                    var currentPlot = await plotGrain.GetSnapshotAsync();
                    var cost = BlueprintCatalog.GetEffectiveResidentialCost(bp, currentPlot.Tier);
                    if (_ledger.TrySpendAvailable(cost).Succeeded)
                    {
                        await plotGrain.StartBuildAsync(_snapshot.ResidentId, bp.Id, bp.Aesthetic, bp.Tier);
                    }
                }

                break;

            case ProposeTradeAction trade:
                var proposalId = Guid.NewGuid();
                var proposalGrain = GrainFactory.GetGrain<IProposalGrain>(proposalId);
                await proposalGrain.InitiateAsync(
                    _snapshot.ShardId,
                    _snapshot.ResidentId,
                    ProposalType.Trade,
                    JsonSerializer.Serialize(trade, JsonOptions),
                    [trade.TargetResidentId],
                    [new ResourceAmount(trade.OfferResource, trade.OfferQty)],
                    clock.GetProposalExpiryTick(ProposalType.Trade));
                _outgoingProposalsToday++;
                break;

            case IdleScoutAction:
                break;
        }
    }

    private async Task ExecuteReclamationAsync(long tickNumber)
    {
        if (_snapshot is null)
        {
            return;
        }

        var refunded = _ledger.RefundAllEscrows();
        foreach (var pid in refunded)
        {
            _activeEscrows.Remove(pid);
        }

        if (_snapshot.OwnedPlotId.HasValue)
        {
            var plotId = _snapshot.OwnedPlotId.Value;
            var plotGrain = GrainFactory.GetGrain<IPlotGrain>(ShardKeys.PlotKey(_snapshot.ShardId, plotId));
            var plotSnap = await plotGrain.GetSnapshotAsync();
            await repository.SaveMuseumArchiveAsync(
                _snapshot.ShardId,
                plotId,
                _snapshot.ResidentId,
                _snapshot.UserId,
                JsonSerializer.Serialize(plotSnap, JsonOptions));

            // Reclaim plot directly on leaf IPlotGrain (never re-enter INeighborhoodGrain during OnShardTickAsync -> preserves ADR-001 acyclic call graph!)
            await plotGrain.ReclaimToVacantAsync(_snapshot.ResidentId);
        }

        _snapshot = _snapshot with
        {
            OwnedPlotId = null,
            Status = ResidentStatus.Archived,
            ActivityStatus = AgentActivityStatus.Vacation,
            Inventory = _ledger.ToBalanceDtos(),
            StateVersion = _snapshot.StateVersion + 1
        };

        await PersistTier1StateAsync();

        await notifications.EmitAsync(new UserNotificationDto(
            Guid.NewGuid(),
            _snapshot.UserId,
            _snapshot.ShardId,
            NotificationKind.PlotReclaimedDay21,
            "Plot Archived to Neighborhood Museum",
            "Your inactive plot was preserved in the Neighborhood Museum and released for Waitlist #1. Any completed co-owned landmarks remain preserved under Emeritus status.",
            IsRead: false,
            clock.GetUtcAtTick(tickNumber)));

        var waitlist = GrainFactory.GetGrain<IWaitlistGrain>(_snapshot.ShardId);
        await waitlist.NotifySeatVacatedAsync(tickNumber);
    }

    private async Task OnDeliberationWatchdogTimeoutAsync(Guid requestId)
    {
        if (_snapshot is null || _pendingDeliberationRequestId != requestId)
        {
            return;
        }

        GrainsLog.WatchdogTimeoutFired(logger, _snapshot.ResidentId, requestId);
        CancelDeliberationAndRefundCp();
        await RecordMemoryAsync("WATCHDOG_TIMEOUT", "GPU inference timed out; refunded CP and fell back to IDLE_SCOUT.", 0.25f);
        await PersistTier1StateAsync();
    }

    private void CancelDeliberationAndRefundCp()
    {
        _deliberationWatchdog?.Dispose();
        _deliberationWatchdog = null;
        _pendingDeliberationRequestId = null;

        if (_snapshot is not null)
        {
            var refunded = Math.Min(ShardKeys.MaxCivicEnergy, _snapshot.CivicEnergy + _reservedDeliberationCp);
            _reservedDeliberationCp = 0;
            _snapshot = _snapshot with
            {
                CivicEnergy = refunded,
                ActivityStatus = AgentActivityStatus.Idle,
                StateVersion = _snapshot.StateVersion + 1
            };
        }
    }

    private async Task RecordMemoryAsync(string eventType, string summary, float importance)
    {
        if (_snapshot is null)
        {
            return;
        }

        var pool = GrainFactory.GetGrain<IInferencePoolGrain>(0);
        var embedding = await pool.ComputeEmbeddingAsync(summary, EmbeddingKind.Document);
        var mem = new StoredAgentMemory(
            Guid.NewGuid(),
            _snapshot.ResidentId,
            _snapshot.ShardId,
            eventType,
            summary,
            importance,
            embedding,
            clock.CurrentUtc);

        _memories.Add(mem);
        tier2Channel.EnqueueMemory(mem);
    }

    private Task PersistTier1StateAsync()
    {
        if (_snapshot is null)
        {
            return Task.CompletedTask;
        }

        var state = new ResidentStoredState(
            _snapshot,
            _vectors,
            _subscriptionTier,
            _highestWarningDaySent,
            _outgoingProposalsToday,
            _recapsRunToday,
            _activeEscrows,
            _lastQuotaResetRealDayUtc);

        return repository.SaveResidentAndInventoryAsync(state);
    }

    private static DateOnly GetQuotaDay(DateTimeOffset utc, int refillUtcHour)
    {
        var clampedHour = Math.Clamp(refillUtcHour, 0, 23);
        return DateOnly.FromDateTime(utc.AddHours(-clampedHour).UtcDateTime);
    }

    private static (string Title, string Body) ExtractEscalationNotificationCopy(HumanEscalationDto escalation)
    {
        var fallbackTitle = $"Action Needed: {escalation.CardType}";
        const string fallbackBody = "Your agent queued a high-stakes civic decision card awaiting your human ratification.";
        if (string.IsNullOrWhiteSpace(escalation.SummaryJson))
        {
            return (fallbackTitle, fallbackBody);
        }

        try
        {
            using var doc = JsonDocument.Parse(escalation.SummaryJson);
            var root = doc.RootElement;
            var title = root.TryGetProperty("title", out var t) && !string.IsNullOrWhiteSpace(t.GetString())
                ? $"Action Needed: {t.GetString()}"
                : fallbackTitle;
            var summary = root.TryGetProperty("summary", out var s) && !string.IsNullOrWhiteSpace(s.GetString())
                ? s.GetString()!
                : fallbackBody;
            return (title, summary);
        }
        catch (JsonException)
        {
            return (fallbackTitle, fallbackBody);
        }
    }
}
