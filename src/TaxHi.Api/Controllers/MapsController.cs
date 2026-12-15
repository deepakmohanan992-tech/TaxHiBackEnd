using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Maps;
using TaxHi.Application.Services;

namespace TaxHi.Api.Controllers;

// Anonymous like api/search (customers pick locations before signing in); rate-limited to protect the Google quota.
[ApiController]
[AllowAnonymous]
[EnableRateLimiting("maps")]
[Route("api/Maps")]
public sealed class MapsController(
    IGoogleMapsService mapsService,
    IBookingEngineStateService stateService,
    IUserContext userContext) : ControllerBase
{
    private readonly IGoogleMapsService mapsService = mapsService;

    [HttpPost("Autocomplete")]
    public async Task<ActionResult<CommonResponse<IReadOnlyList<PlaceSuggestionDto>>>> Autocomplete(
        [FromBody] PlaceAutocompleteRequest request,
        CancellationToken cancellationToken)
    {
        var response = await mapsService.AutocompleteAsync(request, cancellationToken);

        // A vendor with configured states only sees suggestions inside them; no configured states = unchanged response.
        if (response.Success && response.Data is { Count: > 0 } suggestions)
        {
            var filtered = await stateService.FilterSuggestionsAsync(userContext.VendorId, suggestions, cancellationToken);
            if (filtered.Count != suggestions.Count)
            {
                response.Data = filtered;
                if (filtered.Count == 0) response.Message = "No locations found in this vendor's service area.";
            }
        }

        return StatusCode(response.StatusCode, response);
    }

    [HttpGet("PlaceDetails/{placeId}")]
    public async Task<ActionResult<CommonResponse<PlaceDetailsDto>>> PlaceDetails(
        string placeId,
        [FromQuery] string? sessionToken,
        CancellationToken cancellationToken)
    {
        var response = await mapsService.GetPlaceDetailsAsync(placeId, sessionToken, cancellationToken);
        return StatusCode(response.StatusCode, response);
    }

    [HttpPost("ComputeRoute")]
    public async Task<ActionResult<CommonResponse<RouteResultDto>>> ComputeRoute(
        [FromBody] ComputeRouteRequest request,
        CancellationToken cancellationToken)
    {
        // State validation runs first; only validated locations reach Google computeRoutes.
        var notAllowed = await stateService.ValidateLocationsAsync(userContext.VendorId,
        [
            new LocationToValidate(null, (decimal)request.PickupLatitude, (decimal)request.PickupLongitude, "The pickup location"),
            new LocationToValidate(null, (decimal)request.DropLatitude, (decimal)request.DropLongitude, "The drop location")
        ], cancellationToken);
        if (notAllowed is { } rejected)
        {
            return BadRequest(new CommonResponse<RouteResultDto>
            {
                Success = false,
                StatusCode = StatusCodes.Status400BadRequest,
                Message = rejected.Message,
                ErrorCode = rejected.Code
            });
        }

        var response = await mapsService.ComputeRouteAsync(request, cancellationToken);
        return StatusCode(response.StatusCode, response);
    }
}
