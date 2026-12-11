using System.Text.Json;
using District50.Contracts;
using District50.Contracts.Actions;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Clock;
using District50.Domain.Economy;
using District50.Domain.Rules;
using District50.Grains.Notifications;
using District50.Grains.Persistence;
using Orleans;

namespace District50.Grains.Grains;

/// <summary>
/// Multi-agent proposal FSM + Reserve/Commit/Refund escrow orchestrator (ADR-001, FR-06, NFR-04).
/// Strictly respects the acyclic call hierarchy: calls IResidentAgentGrain ONLY for read/escrow operations,
/// and ILandmarkGrain / INeighborhoodGrain upon ratification.
/// </summary>
internal sealed class ProposalGrain(
    IDistrict50Repository repository,
    ISimulationClock clock,
    IUserNotificationSink notifications) : Grain, IProposalGrain
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private ProposalSnapshotDto? _state;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        _state = await repository.GetProposalAsync(this.GetPrimaryKey(), cancellationToken);
        await base.OnActivateAsync(cancellationToken);
    }

    public Task<ProposalSnapshotDto> GetSnapshotAsync()
    {
        if (_state is null)
        {
            throw new InvalidOperationException($"Proposal '{this.GetPrimaryKey()}' does not exist.");
        }

        return Task.FromResult(_state);
    }

    public async Task<CommandResult> InitiateAsync(
        string shardId,
        string initiatorResidentId,
        ProposalType type,
        string payloadJson,
        IReadOnlyList<string> targetResidentIds,
        IReadOnlyList<ResourceAmount> initiatorEscrow,
        long expiresAtTick)
    {
        if (_state is not null)
        {
            return CommandResult.Fail("PROPOSAL_ALREADY_EXISTS", "Proposal has already been initiated.");
        }

        var proposalId = this.GetPrimaryKey();
        if (initiatorEscrow.Count > 0)
        {
            var initiatorGrain = GrainFactory.GetGrain<IResidentAgentGrain>(initiatorResidentId);
            var reserveResult = await initiatorGrain.ReserveResourcesAsync(proposalId, initiatorEscrow);
            if (!reserveResult.Succeeded)
            {
                return reserveResult;
            }
        }

        var requiresHumanRatification = type is ProposalType.Landmark or ProposalType.PlotSwap or ProposalType.Zoning;
        var participants = new List<ProposalParticipantDto>(1 + targetResidentIds.Count)
        {
            new(
                initiatorResidentId,
                requiresHumanRatification ? ProposalResponseStatus.Pending : ProposalResponseStatus.Accepted,
                initiatorEscrow.ToArray(),
                requiresHumanRatification ? null : clock.CurrentUtc)
        };

        foreach (var targetId in targetResidentIds.Distinct(StringComparer.Ordinal))
        {
            if (!string.Equals(targetId, initiatorResidentId, StringComparison.Ordinal))
            {
                participants.Add(new ProposalParticipantDto(targetId, ProposalResponseStatus.Pending, [], null));
            }
        }

        _state = new ProposalSnapshotDto(
            proposalId,
            shardId,
            initiatorResidentId,
            type,
            ProposalStatus.Proposed,
            payloadJson,
            expiresAtTick,
            clock.GetUtcAtTick(expiresAtTick),
            participants.ToArray());

        await repository.SaveProposalAsync(_state);
        return CommandResult.Ok();
    }

    public async Task<CommandResult> InitiatePooledAsync(
        string shardId,
        string initiatorResidentId,
        ProposalType type,
        string payloadJson,
        IReadOnlyList<ProposalContributionDto> contributions,
        long expiresAtTick)
    {
        if (_state is not null)
        {
            return CommandResult.Fail("PROPOSAL_ALREADY_EXISTS", "Proposal has already been initiated.");
        }

        ArgumentNullException.ThrowIfNull(contributions);
        if (contributions.Count < 2)
        {
            return CommandResult.Fail("INSUFFICIENT_PARTICIPANTS", "A pooled proposal requires at least 2 participants.");
        }

        var distinctCount = contributions.Select(c => c.ResidentId).Distinct(StringComparer.Ordinal).Count();
        if (distinctCount != contributions.Count)
        {
            return CommandResult.Fail("DUPLICATE_PARTICIPANT", "Proposal participants must be distinct.");
        }

        if (!contributions.Any(c => string.Equals(c.ResidentId, initiatorResidentId, StringComparison.Ordinal)))
        {
            return CommandResult.Fail("INITIATOR_NOT_PARTICIPANT", "Initiator must be included in pooled contributions.");
        }

        var proposalId = this.GetPrimaryKey();
        var orderedContributions = contributions
            .OrderBy(c => c.ResidentId, StringComparer.Ordinal)
            .ToArray();

        // Atomically reserve every participant's pooled share in deterministic ResidentId order (NFR-04).
        // Any failure rolls back all earlier reservations immediately.
        var reserved = new List<ProposalContributionDto>(orderedContributions.Length);
        foreach (var contrib in orderedContributions)
        {
            if (contrib.Escrow.Count > 0)
            {
                var grain = GrainFactory.GetGrain<IResidentAgentGrain>(contrib.ResidentId);
                var reserveResult = await grain.ReserveResourcesAsync(proposalId, contrib.Escrow);
                if (!reserveResult.Succeeded)
                {
                    foreach (var prev in reserved)
                    {
                        if (prev.Escrow.Count > 0)
                        {
                            await GrainFactory.GetGrain<IResidentAgentGrain>(prev.ResidentId).RefundEscrowAsync(proposalId);
                        }
                    }

                    return reserveResult;
                }
            }

            reserved.Add(contrib);
        }

        var requiresHumanRatification = type is ProposalType.Landmark or ProposalType.PlotSwap or ProposalType.Zoning;
        var participants = orderedContributions
            .Select(c =>
            {
                var isAutoAccepted = !requiresHumanRatification && string.Equals(c.ResidentId, initiatorResidentId, StringComparison.Ordinal);
                return new ProposalParticipantDto(
                    c.ResidentId,
                    isAutoAccepted ? ProposalResponseStatus.Accepted : ProposalResponseStatus.Pending,
                    c.Escrow.ToArray(),
                    isAutoAccepted ? clock.CurrentUtc : null);
            })
            .ToArray();

        _state = new ProposalSnapshotDto(
            proposalId,
            shardId,
            initiatorResidentId,
            type,
            ProposalStatus.Proposed,
            payloadJson,
            expiresAtTick,
            clock.GetUtcAtTick(expiresAtTick),
            participants);

        await repository.SaveProposalAsync(_state);
        return CommandResult.Ok();
    }

    public async Task<CommandResult> RespondAsync(
        string residentId,
        ProposalDecision decision,
        IReadOnlyList<ResourceAmount>? respondentEscrow = null,
        string? counterPayloadJson = null)
    {
        if (_state is null)
        {
            return CommandResult.Fail("PROPOSAL_NOT_FOUND", "Proposal does not exist.");
        }

        if (_state.Status is not (ProposalStatus.Proposed or ProposalStatus.Countered))
        {
            return CommandResult.Fail("PROPOSAL_CLOSED", $"Proposal is already {_state.Status}.");
        }

        var participantIndex = -1;
        for (var i = 0; i < _state.Participants.Count; i++)
        {
            if (string.Equals(_state.Participants[i].ResidentId, residentId, StringComparison.Ordinal))
            {
                participantIndex = i;
                break;
            }
        }

        if (participantIndex < 0)
        {
            return CommandResult.Fail("NOT_PARTICIPANT", $"Resident '{residentId}' is not a participant.");
        }

        var participants = _state.Participants.ToList();

        if (decision == ProposalDecision.Reject)
        {
            participants[participantIndex] = participants[participantIndex] with
            {
                ResponseStatus = ProposalResponseStatus.Rejected,
                RespondedAt = clock.CurrentUtc
            };

            await RefundAllParticipantsAsync(participants);
            _state = _state with { Status = ProposalStatus.Rejected, Participants = ClearEscrows(participants) };
            await repository.SaveProposalAsync(_state);
            return CommandResult.Ok();
        }

        if (decision == ProposalDecision.Counter)
        {
            participants[participantIndex] = participants[participantIndex] with
            {
                ResponseStatus = ProposalResponseStatus.Countered,
                RespondedAt = clock.CurrentUtc
            };

            _state = _state with
            {
                Status = ProposalStatus.Countered,
                PayloadJson = string.IsNullOrWhiteSpace(counterPayloadJson) ? _state.PayloadJson : counterPayloadJson,
                Participants = participants.ToArray()
            };

            await repository.SaveProposalAsync(_state);
            return CommandResult.Ok();
        }

        // Accept: escrow respondent's required contribution (if any)
        var escrowed = respondentEscrow is { Count: > 0 } ? respondentEscrow.ToArray() : [];
        if (escrowed.Length > 0)
        {
            var respondentGrain = GrainFactory.GetGrain<IResidentAgentGrain>(residentId);
            var reserveResult = await respondentGrain.ReserveResourcesAsync(_state.ProposalId, escrowed);
            if (!reserveResult.Succeeded)
            {
                return reserveResult;
            }
        }

        participants[participantIndex] = participants[participantIndex] with
        {
            ResponseStatus = ProposalResponseStatus.Accepted,
            EscrowedResources = escrowed,
            RespondedAt = clock.CurrentUtc
        };

        _state = _state with { Participants = participants.ToArray() };

        var allAccepted = participants.All(p => p.ResponseStatus == ProposalResponseStatus.Accepted);
        var isAgentAutonomous = _state.Type is ProposalType.Trade or ProposalType.RoadUpgrade;

        if (allAccepted && isAgentAutonomous)
        {
            await CommitAutonomousProposalAsync(participants);
        }
        else
        {
            await repository.SaveProposalAsync(_state);
        }

        return CommandResult.Ok();
    }

    public async Task<CommandResult> RecordHumanRatificationAsync(string residentId, VoteChoice voteChoice, string? note = null)
    {
        if (_state is null)
        {
            return CommandResult.Fail("PROPOSAL_NOT_FOUND", "Proposal does not exist.");
        }

        if (_state.Status is not (ProposalStatus.Proposed or ProposalStatus.Countered))
        {
            return CommandResult.Fail("PROPOSAL_CLOSED", $"Proposal is already {_state.Status}.");
        }

        var participants = _state.Participants.ToList();
        var idx = participants.FindIndex(p => string.Equals(p.ResidentId, residentId, StringComparison.Ordinal));
        if (idx < 0)
        {
            return CommandResult.Fail("NOT_PARTICIPANT", $"Resident '{residentId}' is not eligible on this proposal.");
        }

        var responseStatus = voteChoice switch
        {
            VoteChoice.Approve => ProposalResponseStatus.Accepted,
            VoteChoice.CounterAmend => ProposalResponseStatus.Countered,
            _ => ProposalResponseStatus.Rejected
        };

        participants[idx] = participants[idx] with { ResponseStatus = responseStatus, RespondedAt = clock.CurrentUtc };

        // Unanimous types (Landmark, PlotSwap) reject immediately on any Veto or CounterAmend,
        // refunding every participant's escrowed resources atomically (NFR-04).
        if (_state.Type is ProposalType.Landmark or ProposalType.PlotSwap)
        {
            if (voteChoice is VoteChoice.Veto or VoteChoice.CounterAmend)
            {
                await RefundAllParticipantsAsync(participants);
                _state = _state with { Status = ProposalStatus.Rejected, Participants = ClearEscrows(participants) };
                await repository.SaveProposalAsync(_state);
                await repository.AppendWorldEventAsync(
                    _state.ShardId, clock.CurrentTick, $"{_state.Type}_REJECTED", residentId, _state.PayloadJson);
                return CommandResult.Ok(
                    voteChoice == VoteChoice.CounterAmend
                        ? "Counter-proposal declined this pitch; all escrowed materials were refunded."
                        : "Proposal vetoed; all escrowed materials were refunded.");
            }

            if (participants.All(p => p.ResponseStatus == ProposalResponseStatus.Accepted))
            {
                if (_state.Type == ProposalType.Landmark)
                {
                    return await CompleteUnanimousLandmarkRatificationAsync(participants);
                }

                await CommitAllEscrowsWithoutExchangeAsync(participants);
                _state = _state with { Status = ProposalStatus.Ratified, Participants = ClearEscrows(participants) };
                await repository.SaveProposalAsync(_state);
                await repository.AppendWorldEventAsync(
                    _state.ShardId, clock.CurrentTick, $"{_state.Type}_RATIFIED", _state.InitiatorResidentId, _state.PayloadJson);
                return CommandResult.Ok();
            }
        }
        else if (_state.Type == ProposalType.Zoning)
        {
            var voted = participants.Count(p => p.ResponseStatus != ProposalResponseStatus.Pending);
            var approved = participants.Count(p => p.ResponseStatus == ProposalResponseStatus.Accepted);
            if (voted == participants.Count)
            {
                var outcome = ZoningCovenantValidator.EvaluateVote(participants.Count, approved, voted);
                _state = _state with
                {
                    Status = outcome.Ratified ? ProposalStatus.Ratified : ProposalStatus.Rejected,
                    Participants = participants.ToArray()
                };
                await repository.SaveProposalAsync(_state);
                return CommandResult.Ok();
            }
        }

        _state = _state with { Participants = participants.ToArray() };
        await repository.SaveProposalAsync(_state);
        return CommandResult.Ok();
    }

    public async Task<bool> ExpireIfElapsedAsync(long currentTick)
    {
        if (_state is null || _state.Status is not (ProposalStatus.Proposed or ProposalStatus.Countered))
        {
            return false;
        }

        if (currentTick < _state.ExpiresAtTick)
        {
            return false;
        }

        var participants = _state.Participants.ToList();
        if (_state.Type == ProposalType.Zoning)
        {
            var voted = participants.Count(p => p.ResponseStatus != ProposalResponseStatus.Pending);
            var approved = participants.Count(p => p.ResponseStatus == ProposalResponseStatus.Accepted);
            var outcome = ZoningCovenantValidator.EvaluateVote(participants.Count, approved, voted);
            _state = _state with { Status = outcome.Ratified ? ProposalStatus.Ratified : ProposalStatus.Expired };
            await repository.SaveProposalAsync(_state);
            return true;
        }

        await RefundAllParticipantsAsync(participants);
        _state = _state with { Status = ProposalStatus.Expired, Participants = ClearEscrows(participants) };
        await repository.SaveProposalAsync(_state);
        await repository.AppendWorldEventAsync(
            _state.ShardId, currentTick, $"{_state.Type}_EXPIRED", _state.InitiatorResidentId, _state.PayloadJson);
        return true;
    }

    private async Task<CommandResult> CompleteUnanimousLandmarkRatificationAsync(List<ProposalParticipantDto> participants)
    {
        if (_state is null)
        {
            return CommandResult.Fail("PROPOSAL_NOT_FOUND", "Proposal does not exist.");
        }

        if (!TryExtractLandmarkTarget(_state.PayloadJson, out var zoneId, out var blueprintId))
        {
            await RefundAllParticipantsAsync(participants);
            _state = _state with { Status = ProposalStatus.Rejected, Participants = ClearEscrows(participants) };
            await repository.SaveProposalAsync(_state);
            return CommandResult.Fail("INVALID_LANDMARK_PAYLOAD", "Landmark proposal payload is missing zone or blueprint ID.");
        }

        var now = clock.CurrentUtc;
        var coOwners = new List<LandmarkCoOwnerDto>(participants.Count);
        foreach (var participant in participants)
        {
            var resSnap = await GrainFactory.GetGrain<IResidentAgentGrain>(participant.ResidentId).GetSnapshotAsync();
            coOwners.Add(new LandmarkCoOwnerDto(resSnap.ResidentId, resSnap.UserId, LandmarkRole.CoOwner, now));
        }

        // Start construction strictly with ONLY the consenting co-owners (zero unconsented padding!).
        var lmGrain = GrainFactory.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(_state.ShardId, zoneId));
        var beginResult = await lmGrain.BeginConstructionAsync(blueprintId, coOwners);
        if (!beginResult.Succeeded)
        {
            // Atomic refund if the landmark zone was taken or specialty/co-owner invariants fail.
            await RefundAllParticipantsAsync(participants);
            _state = _state with { Status = ProposalStatus.Rejected, Participants = ClearEscrows(participants) };
            await repository.SaveProposalAsync(_state);
            return beginResult;
        }

        await CommitAllEscrowsWithoutExchangeAsync(participants);
        _state = _state with { Status = ProposalStatus.Ratified, Participants = ClearEscrows(participants) };
        await repository.SaveProposalAsync(_state);
        await repository.AppendWorldEventAsync(
            _state.ShardId, clock.CurrentTick, "LANDMARK_RATIFIED", _state.InitiatorResidentId, _state.PayloadJson);

        var nowReal = clock.RealWallClockUtc;
        var landmarkName = BlueprintCatalog.GetLandmarkDisplayName(blueprintId);
        foreach (var coOwner in coOwners)
        {
            await notifications.EmitAsync(new UserNotificationDto(
                Guid.NewGuid(),
                coOwner.UserId,
                _state.ShardId,
                NotificationKind.LandmarkRatified,
                $"Unanimously Ratified: {zoneId} · {landmarkName}",
                $"All {coOwners.Count} co-owners approved {landmarkName} ({zoneId})! Pooled materials have been committed and construction has begun.",
                IsRead: false,
                nowReal));
        }

        return CommandResult.Ok($"Unanimously ratified! Construction started on {zoneId} with {coOwners.Count} co-owners.");
    }

    private static bool TryExtractLandmarkTarget(string payloadJson, out string zoneId, out string blueprintId)
    {
        zoneId = string.Empty;
        blueprintId = string.Empty;
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var root = doc.RootElement;
            if ((root.TryGetProperty("landmark_zone_id", out var z) || root.TryGetProperty("landmarkZoneId", out z))
                && (root.TryGetProperty("blueprint_id", out var b) || root.TryGetProperty("blueprintId", out b)))
            {
                zoneId = z.GetString() ?? string.Empty;
                blueprintId = b.GetString() ?? string.Empty;
                return !string.IsNullOrWhiteSpace(zoneId) && !string.IsNullOrWhiteSpace(blueprintId);
            }
        }
        catch (JsonException)
        {
            // invalid JSON handled by returning false
        }

        return false;
    }

    private async Task CommitAutonomousProposalAsync(List<ProposalParticipantDto> participants)
    {
        if (_state is null)
        {
            return;
        }

        if (_state.Type == ProposalType.Trade && participants.Count == 2)
        {
            var initiator = participants[0];
            var respondent = participants[1];

            var initGrain = GrainFactory.GetGrain<IResidentAgentGrain>(initiator.ResidentId);
            var respGrain = GrainFactory.GetGrain<IResidentAgentGrain>(respondent.ResidentId);

            await initGrain.CommitEscrowAsync(_state.ProposalId, respondent.EscrowedResources);
            await respGrain.CommitEscrowAsync(_state.ProposalId, initiator.EscrowedResources);
        }
        else
        {
            await CommitAllEscrowsWithoutExchangeAsync(participants);
            if (_state.Type == ProposalType.RoadUpgrade)
            {
                var roadAction = JsonSerializer.Deserialize<ProposeRoadUpgradeAction>(_state.PayloadJson, JsonOptions);
                if (roadAction is not null)
                {
                    var neighborhood = GrainFactory.GetGrain<INeighborhoodGrain>(_state.ShardId);
                    await neighborhood.UpgradeRoadSegmentAsync(roadAction.RoadSegmentId, roadAction.BlueprintId);
                }
            }
        }

        _state = _state with { Status = ProposalStatus.Ratified, Participants = ClearEscrows(participants) };
        await repository.SaveProposalAsync(_state);
        await repository.AppendWorldEventAsync(
            _state.ShardId, clock.CurrentTick, $"{_state.Type}_RATIFIED", _state.InitiatorResidentId, _state.PayloadJson);
    }

    private async Task CommitAllEscrowsWithoutExchangeAsync(List<ProposalParticipantDto> participants)
    {
        if (_state is null)
        {
            return;
        }

        foreach (var p in participants)
        {
            if (p.EscrowedResources.Count > 0)
            {
                var grain = GrainFactory.GetGrain<IResidentAgentGrain>(p.ResidentId);
                await grain.CommitEscrowAsync(_state.ProposalId);
            }
        }
    }

    private async Task RefundAllParticipantsAsync(List<ProposalParticipantDto> participants)
    {
        if (_state is null)
        {
            return;
        }

        foreach (var p in participants)
        {
            if (p.EscrowedResources.Count > 0)
            {
                var grain = GrainFactory.GetGrain<IResidentAgentGrain>(p.ResidentId);
                await grain.RefundEscrowAsync(_state.ProposalId);
            }
        }
    }

    private static ProposalParticipantDto[] ClearEscrows(List<ProposalParticipantDto> participants) =>
        participants.Select(p => p with { EscrowedResources = [] }).ToArray();
}
