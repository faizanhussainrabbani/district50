using System.Text.Json;
using District50.Contracts;
using District50.Contracts.Actions;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Clock;
using District50.Domain.Rules;
using District50.Grains.Persistence;
using Orleans;

namespace District50.Grains.Grains;

/// <summary>
/// Multi-agent proposal FSM + Reserve/Commit/Refund escrow orchestrator (ADR-001, FR-06, NFR-04).
/// Strictly respects the acyclic call hierarchy: calls IResidentAgentGrain ONLY for escrow operations.
/// </summary>
internal sealed class ProposalGrain(
    IDistrict50Repository repository,
    ISimulationClock clock) : Grain, IProposalGrain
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

        var participants = new List<ProposalParticipantDto>(1 + targetResidentIds.Count)
        {
            new(initiatorResidentId, ProposalResponseStatus.Accepted, initiatorEscrow.ToArray(), clock.CurrentUtc)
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

        // Unanimous types (Landmark, PlotSwap) reject immediately on any Veto
        if (_state.Type is ProposalType.Landmark or ProposalType.PlotSwap)
        {
            if (voteChoice == VoteChoice.Veto)
            {
                await RefundAllParticipantsAsync(participants);
                _state = _state with { Status = ProposalStatus.Rejected, Participants = ClearEscrows(participants) };
                await repository.SaveProposalAsync(_state);
                return CommandResult.Ok();
            }

            if (participants.All(p => p.ResponseStatus == ProposalResponseStatus.Accepted))
            {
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
        return true;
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
