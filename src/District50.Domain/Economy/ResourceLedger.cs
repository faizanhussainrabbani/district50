using District50.Contracts;
using District50.Contracts.Models;

namespace District50.Domain.Economy;

/// <summary>
/// Deterministic per-resident inventory and atomic proposal escrow ledger (NFR-04, §6.4).
/// Enforces: available_qty &gt;= 0, escrowed_qty &gt;= 0, available_qty + escrowed_qty &lt;= 100.
/// </summary>
public sealed class ResourceLedger
{
    private static readonly ResourceType[] AllResources = Enum.GetValues<ResourceType>();

    private readonly Dictionary<ResourceType, int> _available = new(AllResources.Length);
    private readonly Dictionary<ResourceType, int> _escrowed = new(AllResources.Length);
    private readonly Dictionary<Guid, Dictionary<ResourceType, int>> _proposalEscrows = [];

    private ResourceLedger()
    {
        foreach (var r in AllResources)
        {
            _available[r] = 0;
            _escrowed[r] = 0;
        }
    }

    public static ResourceLedger CreateWithWelcomeKit(CraftSpecialty specialty)
    {
        var ledger = new ResourceLedger();
        var ownResource = BlueprintCatalog.GetProducedResource(specialty);

        foreach (var resource in AllResources)
        {
            ledger._available[resource] = resource == ownResource
                ? BlueprintCatalog.WelcomeKitOwnResourceQty
                : BlueprintCatalog.WelcomeKitOtherResourceQty;
        }

        return ledger;
    }

    public static ResourceLedger FromBalances(
        IEnumerable<InventoryBalanceDto> balances,
        IReadOnlyDictionary<Guid, IReadOnlyList<ResourceAmount>>? activeProposalEscrows = null)
    {
        ArgumentNullException.ThrowIfNull(balances);
        var ledger = new ResourceLedger();

        foreach (var b in balances)
        {
            if (b.AvailableQty < 0 || b.EscrowedQty < 0 || b.AvailableQty + b.EscrowedQty > ShardKeys.MaxInventoryPerResource)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(balances),
                    $"Invalid balance for {b.Resource}: available={b.AvailableQty}, escrowed={b.EscrowedQty}.");
            }

            ledger._available[b.Resource] = b.AvailableQty;
            ledger._escrowed[b.Resource] = b.EscrowedQty;
        }

        if (activeProposalEscrows is not null)
        {
            var summedEscrows = new Dictionary<ResourceType, int>(AllResources.Length);
            foreach (var r in AllResources)
            {
                summedEscrows[r] = 0;
            }

            foreach (var (proposalId, bundle) in activeProposalEscrows)
            {
                var aggregated = AggregateBundle(bundle);
                ledger._proposalEscrows[proposalId] = aggregated;
                foreach (var (resource, qty) in aggregated)
                {
                    summedEscrows[resource] += qty;
                }
            }

            foreach (var r in AllResources)
            {
                if (summedEscrows[r] != ledger._escrowed[r])
                {
                    throw new InvalidOperationException(
                        $"Escrow integrity mismatch for {r}: balance escrowed={ledger._escrowed[r]} vs proposal sum={summedEscrows[r]}.");
                }
            }
        }

        return ledger;
    }

    public int GetAvailable(ResourceType resource) => _available[resource];
    public int GetEscrowed(ResourceType resource) => _escrowed[resource];
    public int GetTotal(ResourceType resource) => _available[resource] + _escrowed[resource];
    public int GetGrandTotalUnits() => AllResources.Sum(GetTotal);
    public bool HasEscrowFor(Guid proposalId) => _proposalEscrows.ContainsKey(proposalId);
    public IReadOnlyCollection<Guid> ActiveEscrowProposalIds => _proposalEscrows.Keys;

    public bool HasSufficientAvailable(IReadOnlyDictionary<ResourceType, int> required)
    {
        ArgumentNullException.ThrowIfNull(required);
        foreach (var (resource, qty) in required)
        {
            if (qty < 0 || _available[resource] < qty)
            {
                return false;
            }
        }

        return true;
    }

    public bool CanReceiveWithoutOverflow(IReadOnlyList<ResourceAmount> incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        var aggregated = AggregateBundle(incoming);
        foreach (var (resource, qty) in aggregated)
        {
            if (GetTotal(resource) + qty > ShardKeys.MaxInventoryPerResource)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Applies deterministic passive resource generation (+1 unit per production cycle when Active, clamped at cap 100).
    /// Returns units actually added (0 when capped or in VacationMode/Archived).
    /// </summary>
    public int ApplyPassiveProduction(CraftSpecialty specialty, ResidentStatus status)
    {
        if (status != ResidentStatus.Active)
        {
            return 0;
        }

        var produced = BlueprintCatalog.GetProducedResource(specialty);
        var headroom = ShardKeys.MaxInventoryPerResource - GetTotal(produced);
        if (headroom <= 0)
        {
            return 0;
        }

        var added = Math.Min(BlueprintCatalog.PassiveProductionUnitsPerCycle, headroom);
        _available[produced] += added;
        return added;
    }

    /// <summary>
    /// Atomically deducts available resources (e.g. direct residential START_BUILD).
    /// </summary>
    public CommandResult TrySpendAvailable(IReadOnlyDictionary<ResourceType, int> costs)
    {
        ArgumentNullException.ThrowIfNull(costs);
        foreach (var (resource, qty) in costs)
        {
            if (qty < 0)
            {
                return CommandResult.Fail("INVALID_COST", $"Negative cost for {resource} is invalid.");
            }

            if (_available[resource] < qty)
            {
                return CommandResult.Fail("INSUFFICIENT_RESOURCES", $"Need {qty} {resource}, have {_available[resource]} available.");
            }
        }

        foreach (var (resource, qty) in costs)
        {
            _available[resource] -= qty;
        }

        return CommandResult.Ok();
    }

    /// <summary>
    /// Atomically reserves resources from available into escrowed for a specific proposal (NFR-04).
    /// </summary>
    public CommandResult ReserveForProposal(Guid proposalId, IReadOnlyList<ResourceAmount> bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        if (proposalId == Guid.Empty)
        {
            return CommandResult.Fail("INVALID_PROPOSAL_ID", "Proposal ID cannot be empty.");
        }

        if (_proposalEscrows.ContainsKey(proposalId))
        {
            return CommandResult.Fail("ESCROW_ALREADY_EXISTS", $"Resources are already escrowed for proposal {proposalId}.");
        }

        if (bundle.Count == 0)
        {
            return CommandResult.Fail("EMPTY_BUNDLE", "Escrow bundle cannot be empty.");
        }

        foreach (var item in bundle)
        {
            if (item.Quantity <= 0)
            {
                return CommandResult.Fail("INVALID_QUANTITY", $"Escrow quantity for {item.Resource} must be positive.");
            }
        }

        var aggregated = AggregateBundle(bundle);
        foreach (var (resource, qty) in aggregated)
        {
            if (_available[resource] < qty)
            {
                return CommandResult.Fail("INSUFFICIENT_RESOURCES", $"Need {qty} {resource}, have {_available[resource]} available.");
            }
        }

        foreach (var (resource, qty) in aggregated)
        {
            _available[resource] -= qty;
            _escrowed[resource] += qty;
        }

        _proposalEscrows[proposalId] = aggregated;
        return CommandResult.Ok();
    }

    /// <summary>
    /// Commits a proposal's escrowed resources (deducting them permanently) and optionally credits incoming traded resources
    /// clamped cleanly to the 100-unit per-resource cap.
    /// </summary>
    public CommandResult CommitEscrow(Guid proposalId, IReadOnlyList<ResourceAmount>? incomingBundle = null)
    {
        if (!_proposalEscrows.TryGetValue(proposalId, out var reserved))
        {
            return CommandResult.Fail("ESCROW_NOT_FOUND", $"No active escrow found for proposal {proposalId}.");
        }

        Dictionary<ResourceType, int>? incomingAggregated = null;
        if (incomingBundle is { Count: > 0 })
        {
            foreach (var item in incomingBundle)
            {
                if (item.Quantity <= 0)
                {
                    return CommandResult.Fail("INVALID_QUANTITY", $"Incoming quantity for {item.Resource} must be positive.");
                }
            }

            incomingAggregated = AggregateBundle(incomingBundle);
        }

        foreach (var (resource, qty) in reserved)
        {
            _escrowed[resource] -= qty;
        }

        _proposalEscrows.Remove(proposalId);

        if (incomingAggregated is not null)
        {
            foreach (var (resource, qty) in incomingAggregated)
            {
                var headroom = ShardKeys.MaxInventoryPerResource - GetTotal(resource);
                var credited = Math.Min(qty, Math.Max(0, headroom));
                _available[resource] += credited;
            }
        }

        return CommandResult.Ok();
    }

    /// <summary>
    /// Refunds a proposal's escrowed resources back to available (idempotent if already refunded).
    /// </summary>
    public bool RefundEscrow(Guid proposalId)
    {
        if (!_proposalEscrows.Remove(proposalId, out var reserved))
        {
            return false;
        }

        foreach (var (resource, qty) in reserved)
        {
            _escrowed[resource] -= qty;
            _available[resource] += qty;
        }

        return true;
    }

    /// <summary>
    /// Refunds all active escrows (invoked when transitioning to VacationMode or Archiving).
    /// </summary>
    public IReadOnlyList<Guid> RefundAllEscrows()
    {
        var refundedIds = _proposalEscrows.Keys.ToList();
        foreach (var proposalId in refundedIds)
        {
            RefundEscrow(proposalId);
        }

        return refundedIds;
    }

    public IReadOnlyList<InventoryBalanceDto> ToBalanceDtos() =>
        AllResources
            .Select(r => new InventoryBalanceDto(r, _available[r], _escrowed[r]))
            .ToArray();

    private static Dictionary<ResourceType, int> AggregateBundle(IReadOnlyList<ResourceAmount> bundle)
    {
        var aggregated = new Dictionary<ResourceType, int>();
        foreach (var item in bundle)
        {
            aggregated[item.Resource] = aggregated.TryGetValue(item.Resource, out var existing)
                ? checked(existing + item.Quantity)
                : item.Quantity;
        }

        return aggregated;
    }
}
