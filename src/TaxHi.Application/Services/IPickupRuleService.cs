using TaxHi.Application.Models;

namespace TaxHi.Application.Services;

public interface IPickupRuleService
{
    /// <summary>
    /// Active pickup rules of the vendor's active states (TaxhiBEPickupRules joined to TaxhiBEStatesForBookingEngine). Empty when
    /// there is no vendor, none are configured or the table is not deployed, in which case the existing pickup window applies.
    /// </summary>
    Task<IReadOnlyList<PickupRule>> GetActiveRulesAsync(int? vendorId, CancellationToken cancellationToken = default);
}
