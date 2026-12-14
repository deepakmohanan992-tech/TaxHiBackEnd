using TaxHi.Application.Models;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Helpers;

namespace TaxHi.Infrastructure.Services;

/// <summary>
/// Filter options limited to the vehicles the cab listing query returns.
/// Each option list ignores its own filter but keeps every other one (vehicle types are worked out without the
/// VehicleType filter, seating capacities without the Seats filter), so choosing one option never hides the others.
/// A request without pickup and drop, or one the listing rejects, gets the vendor's full lists exactly as before.
/// </summary>
public sealed class VehicleFilterOptionsService(
    ILookupRepository lookupRepository,
    IAvailableCabListingService cabListingService) : IVehicleFilterOptionsService
{
    /// <summary>Upper bound on listing pages read (100 rows each); the listing returns one row per vendor and category.</summary>
    private const int MaxListingPages = 20;

    private const int AnyCapacityId = -1;
    private const string AnyCapacityName = "Any capacity";

    public async Task<IReadOnlyList<SelectedItems>> GetVehicleTypesAsync(
        int? vendorId,
        AvailableCabListingRequestDto? listingRequest,
        CancellationToken cancellationToken = default)
    {
        var categories = await ListedCategoriesAsync(vendorId, listingRequest, forVehicleTypes: true, cancellationToken);
        if (categories is null)
            return await lookupRepository.GetVehicleTypesAsync(vendorId, cancellationToken);

        // Same content and order as USP_GetVehicleTypes: named categories, by name then id, no duplicates.
        return categories
            .Where(c => !string.IsNullOrWhiteSpace(c.VehicleCategoryName))
            .DistinctBy(c => c.VehicleCategoryId)
            .OrderBy(c => c.VehicleCategoryName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.VehicleCategoryId)
            .Select(c => new SelectedItems { Id = c.VehicleCategoryId, Value = c.VehicleCategoryName! })
            .ToList();
    }

    public async Task<IReadOnlyList<SelectedItems>> GetSeatingCapacityAsync(
        int? vendorId,
        AvailableCabListingRequestDto? listingRequest,
        CancellationToken cancellationToken = default)
    {
        var categories = await ListedCategoriesAsync(vendorId, listingRequest, forVehicleTypes: false, cancellationToken);
        if (categories is null)
            return await lookupRepository.GetSeatingCapacityAsync(vendorId, cancellationToken);

        var seats = categories
            .Where(c => c.SeatingCapacity is > 0)
            .Select(c => c.SeatingCapacity!.Value)
            .Distinct()
            .Order()
            .ToList();

        // No listed vehicle has a capacity: an empty list (the endpoint's existing not-found response), not a lone "Any capacity".
        if (seats.Count == 0)
            return [];

        // Same content and order as USP_GetSeatingCapacity: "Any capacity" (-1) first, then "N seats" ascending.
        var options = new List<SelectedItems>(seats.Count + 1) { new() { Id = AnyCapacityId, Value = AnyCapacityName } };
        options.AddRange(seats.Select(s => new SelectedItems { Id = s, Value = $"{s} seats" }));
        return options;
    }

    public Task<IReadOnlyList<SelectedItems>> GetFuelTypesAsync(CancellationToken cancellationToken = default) =>
        lookupRepository.GetFuelTypesAsync(cancellationToken);

    /// <summary>
    /// The categories of the vehicles the listing query returns (empty when it lists none), or null when there is no
    /// usable listing query and the caller should fall back to the vendor-wide lookup.
    /// </summary>
    private async Task<IReadOnlyList<VehicleCategoryOption>?> ListedCategoriesAsync(
        int? vendorId,
        AvailableCabListingRequestDto? listingRequest,
        bool forVehicleTypes,
        CancellationToken cancellationToken)
    {
        if (listingRequest is null || !listingRequest.HasLocations())
            return null;

        var request = listingRequest.Copy(
            currentPage: 1,
            pageSize: 100,
            vendorId: vendorId ?? listingRequest.VendorId,
            vehicleType: forVehicleTypes ? null : listingRequest.VehicleType,
            seats: forVehicleTypes ? listingRequest.Seats : AnyCapacityId);

        var outcome = await cabListingService.GetAllAsync(request, MaxListingPages, cancellationToken);
        if (!outcome.Succeeded)
            return null;

        var categoryIds = (outcome.Result!.Items ?? [])
            .Where(row => row?.VehicleCategoryId is > 0)
            .Select(row => row.VehicleCategoryId!.Value)
            .Distinct()
            .ToList();

        if (categoryIds.Count == 0)
            return [];

        return await lookupRepository.GetVehicleCategoriesAsync(categoryIds, cancellationToken) ?? [];
    }
}
