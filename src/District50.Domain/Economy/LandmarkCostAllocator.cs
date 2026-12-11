using District50.Contracts;
using District50.Contracts.Models;

namespace District50.Domain.Economy;

public sealed record LandmarkAllocationResult(
    bool Succeeded,
    string? ErrorCode,
    string? Message,
    IReadOnlyList<ProposalContributionDto> Contributions)
{
    public static LandmarkAllocationResult Ok(IReadOnlyList<ProposalContributionDto> contributions) =>
        new(true, null, null, contributions);

    public static LandmarkAllocationResult Fail(string errorCode, string message) =>
        new(false, errorCode, message, []);
}

/// <summary>
/// Deterministic pooled resource allocator for 3–5 co-owner communal landmarks (§6.4, §6.5, NFR-04).
/// Prefers each craftsperson's produced specialty material first, then splits remaining costs round-robin
/// across co-owners with available headroom — guaranteeing exact cost conservation without exceeding
/// any resident's available inventory.
/// </summary>
public static class LandmarkCostAllocator
{
    public static LandmarkAllocationResult TryAllocatePooledCost(
        LandmarkBlueprint blueprint,
        IReadOnlyList<ResidentSnapshotDto> coOwners)
    {
        ArgumentNullException.ThrowIfNull(blueprint);
        ArgumentNullException.ThrowIfNull(coOwners);

        if (coOwners.Count < blueprint.MinCoOwners || coOwners.Count > blueprint.MaxCoOwners)
        {
            return LandmarkAllocationResult.Fail(
                "INVALID_CO_OWNER_COUNT",
                $"Landmark '{blueprint.Id}' requires {blueprint.MinCoOwners}..{blueprint.MaxCoOwners} co-owners, got {coOwners.Count}.");
        }

        var distinctResidents = coOwners.Select(c => c.ResidentId).Distinct(StringComparer.Ordinal).Count();
        var distinctUsers = coOwners.Select(c => c.UserId).Distinct(StringComparer.Ordinal).Count();
        if (distinctResidents != coOwners.Count || distinctUsers != coOwners.Count)
        {
            return LandmarkAllocationResult.Fail(
                "DUPLICATE_CO_OWNER",
                "Landmark co-owners must be distinct residents and distinct human users.");
        }

        if (coOwners.Any(c => c.Status != ResidentStatus.Active))
        {
            return LandmarkAllocationResult.Fail(
                "CO_OWNER_NOT_ACTIVE",
                "All landmark co-owners must be active.");
        }

        var distinctSpecialties = coOwners.Select(c => c.Specialty).Distinct().Count();
        if (distinctSpecialties < blueprint.MinDistinctSpecialties)
        {
            return LandmarkAllocationResult.Fail(
                "INSUFFICIENT_SPECIALTY_DIVERSITY",
                $"Landmark '{blueprint.Id}' requires at least {blueprint.MinDistinctSpecialties} distinct Craft Specialties, got {distinctSpecialties}.");
        }

        var ordered = coOwners.OrderBy(c => c.ResidentId, StringComparer.Ordinal).ToArray();
        var remainingAvailable = ordered.ToDictionary(
            c => c.ResidentId,
            c => Enum.GetValues<ResourceType>().ToDictionary(
                r => r,
                r => c.Inventory.FirstOrDefault(i => i.Resource == r)?.AvailableQty ?? 0),
            StringComparer.Ordinal);

        var allocated = ordered.ToDictionary(
            c => c.ResidentId,
            _ => new Dictionary<ResourceType, int>(),
            StringComparer.Ordinal);

        foreach (var (resource, requiredQty) in blueprint.Costs.OrderBy(kvp => kvp.Key))
        {
            if (requiredQty <= 0)
            {
                continue;
            }

            var totalAvailable = ordered.Sum(c => remainingAvailable[c.ResidentId][resource]);
            if (totalAvailable < requiredQty)
            {
                return LandmarkAllocationResult.Fail(
                    "INSUFFICIENT_POOLED_RESOURCES",
                    $"Pooled {resource} is {totalAvailable}/{requiredQty} required for '{blueprint.Id}'.");
            }

            var needed = requiredQty;

            // Pass 1: Craft specialists who produce this resource supply it first (even round-robin among producers).
            var producers = ordered
                .Where(c => BlueprintCatalog.GetProducedResource(c.Specialty) == resource)
                .ToArray();

            needed = DistributeRoundRobin(producers, resource, needed, remainingAvailable, allocated);

            // Pass 2: Distribute any remaining cost evenly round-robin across all co-owners with available stock.
            if (needed > 0)
            {
                needed = DistributeRoundRobin(ordered, resource, needed, remainingAvailable, allocated);
            }

            if (needed > 0)
            {
                return LandmarkAllocationResult.Fail(
                    "ALLOCATION_INVARIANT_FAILED",
                    $"Failed to allocate {requiredQty} {resource} for '{blueprint.Id}'.");
            }
        }

        var contributions = ordered
            .Select(c => new ProposalContributionDto(
                c.ResidentId,
                allocated[c.ResidentId]
                    .Where(kvp => kvp.Value > 0)
                    .OrderBy(kvp => kvp.Key)
                    .Select(kvp => new ResourceAmount(kvp.Key, kvp.Value))
                    .ToArray()))
            .ToArray();

        return LandmarkAllocationResult.Ok(contributions);
    }

    private static int DistributeRoundRobin(
        ResidentSnapshotDto[] candidates,
        ResourceType resource,
        int needed,
        Dictionary<string, Dictionary<ResourceType, int>> remainingAvailable,
        Dictionary<string, Dictionary<ResourceType, int>> allocated)
    {
        if (candidates.Length == 0 || needed <= 0)
        {
            return needed;
        }

        while (needed > 0)
        {
            var progressed = false;
            foreach (var candidate in candidates)
            {
                if (needed <= 0)
                {
                    break;
                }

                var avail = remainingAvailable[candidate.ResidentId][resource];
                if (avail <= 0)
                {
                    continue;
                }

                remainingAvailable[candidate.ResidentId][resource] = avail - 1;
                allocated[candidate.ResidentId][resource] =
                    allocated[candidate.ResidentId].TryGetValue(resource, out var cur) ? cur + 1 : 1;
                needed--;
                progressed = true;
            }

            if (!progressed)
            {
                break;
            }
        }

        return needed;
    }
}
