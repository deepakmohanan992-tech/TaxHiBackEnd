using TaxHi.Application.Models;

namespace TaxHi.Application.Services;

/// <summary>
/// The availableCabListing pipeline (request validation, route distance, trip mode and yard distances, then the
/// listing procedure), shared by the search endpoint and the lookup filter options so both see the same vehicles.
/// </summary>
public interface IAvailableCabListingService
{
    /// <summary>One page of the listing, exactly as <c>POST api/search/availableCabListing</c> returns it.</summary>
    Task<AvailableCabListingOutcome> GetAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every row of the listing for <paramref name="request"/> (its paging is ignored): the distance and trip context
    /// are worked out once, then the pages are read in turn, at most <paramref name="maxPages"/> of them.
    /// </summary>
    Task<AvailableCabListingOutcome> GetAllAsync(AvailableCabListingRequestDto request, int maxPages, CancellationToken cancellationToken = default);
}

/// <summary>A listing, or the 400 error (code and message) the request was rejected with.</summary>
public sealed record AvailableCabListingOutcome(PagedResult<AvailableCabListing>? Result, string? ErrorCode = null, string? ErrorMessage = null)
{
    public bool Succeeded => Result is not null;

    public static AvailableCabListingOutcome Fail(string errorMessage, string errorCode) => new(null, errorCode, errorMessage);
}
