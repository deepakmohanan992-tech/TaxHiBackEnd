using TaxHi.Application.Models;

namespace TaxHi.Application.Repositories;

/// <summary>Read-only access to TaxhiBEPickupRules joined to TaxhiBEStatesForBookingEngine.</summary>
public interface IPickupRuleRepository
{
    /// <summary>Active rules of the vendor's active states (state name included).</summary>
    Task<IReadOnlyList<PickupRule>> GetActiveRulesAsync(int vendorId, CancellationToken cancellationToken = default);
}
