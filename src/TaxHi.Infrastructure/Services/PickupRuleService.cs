using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using TaxHi.Application.Models;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;

namespace TaxHi.Infrastructure.Services;

/// <summary>
/// Reads TaxhiBEPickupRules through the vendor's TaxhiBEStatesForBookingEngine rows (both maintained in SQL Server).
/// Cached briefly so manual edits show up within a minute.
/// </summary>
public sealed class PickupRuleService(
    IPickupRuleRepository repository,
    IMemoryCache cache,
    ILogger<PickupRuleService>? logger = null) : IPickupRuleService
{
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(60);

    public async Task<IReadOnlyList<PickupRule>> GetActiveRulesAsync(int? vendorId, CancellationToken cancellationToken = default)
    {
        // Rules hang off the vendor's states, so without a vendor there are none (default pickup window).
        if (vendorId is not > 0) return [];

        var key = "pickup-rules:" + vendorId.Value;
        if (cache.TryGetValue(key, out IReadOnlyList<PickupRule>? cached) && cached is not null) return cached;

        IReadOnlyList<PickupRule> rules;
        try
        {
            rules = (await repository.GetActiveRulesAsync(vendorId.Value, cancellationToken)).Where(r => r.IsActive).ToList();
        }
        catch (SqlException ex) when (ex.Number is 208 or 2812)
        {
            // Table or procedure not deployed yet: keep the existing pickup window instead of failing searches and bookings.
            logger?.LogWarning(ex, "TaxhiBEPickupRules is not deployed (SQL error {Number}); the default pickup window applies.", ex.Number);
            return [];
        }

        cache.Set(key, rules, CacheTime);
        return rules;
    }
}
