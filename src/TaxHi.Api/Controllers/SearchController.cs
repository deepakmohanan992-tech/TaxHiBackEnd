using Microsoft.AspNetCore.Mvc;
using TaxHi.Application.Models;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;

namespace TaxHi.Api.Controllers;

[ApiController]
[Route("api/search")]
public sealed class SearchController(
    ISearchRepository searchRepository,
    IAirportTerminalService airportTerminalService,
    IAvailableCabListingService cabListingService,
    IPickupWindowService pickupWindowService,
    IUserContext userContext) : ControllerBase
{
    [HttpPost("locations")]
    public async Task<ActionResult<CommonResponse<PagedResult<SelectedItems>>>> GetLocations(
        [FromBody] LocationSearchRequestDto request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Keyword))
        {
            return BadRequest(new CommonResponse<PagedResult<SelectedItems>>
            {
                Success = false,
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "Keyword is required.",
                ErrorCode = "KEYWORD_REQUIRED"
            });
        }

        if (request.CurrentPage < 1)
        {
            return BadRequest(new CommonResponse<PagedResult<SelectedItems>>
            {
                Success = false,
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "CurrentPage must be greater than zero.",
                ErrorCode = "INVALID_CURRENT_PAGE"
            });
        }

        if (request.PageSize is < 1 or > 100)
        {
            return BadRequest(new CommonResponse<PagedResult<SelectedItems>>
            {
                Success = false,
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "PageSize must be between 1 and 100.",
                ErrorCode = "INVALID_PAGE_SIZE"
            });
        }

        var locations = await searchRepository.GetOutstationLocationsBySearchAsync(
            request,
            cancellationToken);

        if (locations.TotalItems == 0 || locations.Items.Count == 0)
        {
            return NotFound(new CommonResponse<PagedResult<SelectedItems>>
            {
                Success = false,
                StatusCode = StatusCodes.Status200OK,
                Message = "No locations found.",
                ErrorCode = "LOCATIONS_NOT_FOUND",
                Data = locations
            });
        }

        return Ok(new CommonResponse<PagedResult<SelectedItems>>
        {
            Success = true,
            StatusCode = StatusCodes.Status200OK,
            Message = "Locations retrieved successfully.",
            Data = locations
        });
    }

    // Active airport terminals assigned to the vendor's active vehicles, each once (popular first). The vendor comes from the vendorId
    // query parameter, read through IUserContext exactly like the lookup endpoints; paging/search from PaginationRequest.
    [HttpGet("airportTerminals")]
    public async Task<ActionResult<CommonResponse<PagedResult<AirportTerminalItem>>>> GetAirportTerminals(
        [FromQuery] PaginationRequest request,
        CancellationToken cancellationToken)
    {
        var response = await airportTerminalService.GetAirportTerminalsAsync(userContext.VendorId, request, cancellationToken);
        return StatusCode(response.StatusCode, response);
    }

    // Earliest pickup date/time for a trip. With active TaxhiBEPickupRules the trip's category decides the minimum advance
    // hours (local within the rule's radius, outstation within the base state, interstate); otherwise, from the pickup's road
    // distance to the vendor's nearest yard: under 100 km -> now + 6 hours; 100 km or more -> the date two days from today.
    // Drop coordinates and place ids are optional and additive (place ids let the server tell the state of each location).
    // The vendor comes from the vendorId query parameter through IUserContext, like the lookup endpoints.
    [HttpGet("pickupWindow")]
    public async Task<ActionResult<CommonResponse<PickupWindow>>> GetPickupWindow(
        [FromQuery] decimal? pickupLatitude,
        [FromQuery] decimal? pickupLongitude,
        [FromQuery] string? pickupPlaceId,
        [FromQuery] decimal? dropLatitude,
        [FromQuery] decimal? dropLongitude,
        [FromQuery] string? dropPlaceId,
        CancellationToken cancellationToken)
    {
        if (pickupLatitude is null or < -90 or > 90 || pickupLongitude is null or < -180 or > 180)
        {
            return BadRequest(new CommonResponse<PickupWindow>
            {
                Success = false,
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "PickupLatitude (-90 to 90) and PickupLongitude (-180 to 180) are required.",
                ErrorCode = "INVALID_PICKUP_COORDINATES"
            });
        }

        if (dropLatitude.HasValue != dropLongitude.HasValue || dropLatitude is < -90 or > 90 || dropLongitude is < -180 or > 180
            || pickupPlaceId?.Length > 300 || dropPlaceId?.Length > 300)
        {
            return BadRequest(new CommonResponse<PickupWindow>
            {
                Success = false,
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "DropLatitude (-90 to 90) and DropLongitude (-180 to 180) must be provided together; place ids are at most 300 characters.",
                ErrorCode = "INVALID_DROP_COORDINATES"
            });
        }

        var others = dropLatitude.HasValue || !string.IsNullOrWhiteSpace(dropPlaceId)
            ? new List<LocationToValidate> { new(dropPlaceId, dropLatitude, dropLongitude, "The drop location") }
            : [];
        var query = new PickupWindowQuery(userContext.VendorId,
            new LocationToValidate(pickupPlaceId, pickupLatitude, pickupLongitude, "The pickup location"), others);
        var window = await pickupWindowService.GetPickupWindowAsync(query, cancellationToken);
        return Ok(new CommonResponse<PickupWindow>
        {
            Success = true,
            StatusCode = StatusCodes.Status200OK,
            Message = "Pickup window retrieved successfully.",
            Data = window
        });
    }

    // Same window as the GET, for a trip with several stops (MultiCity: every leg's drop-off, in order). Each stop is a drop /
    // waypoint for the rules, so an interstate stop on any leg needs the interstate lead time and a far stop makes the trip
    // outstation. At most MaxPickupWindowStops stops; stops with neither coordinates nor a place id are ignored.
    private const int MaxPickupWindowStops = 20;

    [HttpPost("pickupWindow")]
    public async Task<ActionResult<CommonResponse<PickupWindow>>> PostPickupWindow(
        [FromBody] PickupWindowRequestDto request,
        CancellationToken cancellationToken)
    {
        if (request.PickupLatitude is null or < -90 or > 90 || request.PickupLongitude is null or < -180 or > 180)
        {
            return BadRequest(new CommonResponse<PickupWindow>
            {
                Success = false,
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "PickupLatitude (-90 to 90) and PickupLongitude (-180 to 180) are required.",
                ErrorCode = "INVALID_PICKUP_COORDINATES"
            });
        }

        var stops = (request.Stops ?? [])
            .Where(s => s is not null && (s.Latitude.HasValue || s.Longitude.HasValue || !string.IsNullOrWhiteSpace(s.PlaceId)))
            .ToList();
        if (stops.Count > MaxPickupWindowStops || request.PickupPlaceId?.Length > 300
            || stops.Any(s => s.Latitude.HasValue != s.Longitude.HasValue || s.Latitude is < -90 or > 90 || s.Longitude is < -180 or > 180
                || s.PlaceId?.Length > 300))
        {
            return BadRequest(new CommonResponse<PickupWindow>
            {
                Success = false,
                StatusCode = StatusCodes.Status400BadRequest,
                Message = $"Each stop needs Latitude (-90 to 90) and Longitude (-180 to 180) together; place ids are at most 300 characters; at most {MaxPickupWindowStops} stops.",
                ErrorCode = "INVALID_STOP_COORDINATES"
            });
        }

        var others = stops
            .Select((s, i) => new LocationToValidate(string.IsNullOrWhiteSpace(s.PlaceId) ? null : s.PlaceId.Trim(), s.Latitude, s.Longitude, $"Stop {i + 1}"))
            .ToList();
        var query = new PickupWindowQuery(userContext.VendorId,
            new LocationToValidate(string.IsNullOrWhiteSpace(request.PickupPlaceId) ? null : request.PickupPlaceId.Trim(),
                request.PickupLatitude, request.PickupLongitude, "The pickup location"),
            others);
        var window = await pickupWindowService.GetPickupWindowAsync(query, cancellationToken);
        return Ok(new CommonResponse<PickupWindow>
        {
            Success = true,
            StatusCode = StatusCodes.Status200OK,
            Message = "Pickup window retrieved successfully.",
            Data = window
        });
    }

    // Active pickup rules of the vendor's active states (TaxhiBEPickupRules joined to TaxhiBEStatesForBookingEngine), with the
    // state name, rule type and a display label derived from them. An empty list means the default pickup window applies,
    // so this is always a 200. The vendor comes from the vendorId query parameter.
    [HttpGet("pickupRules")]
    public async Task<ActionResult<CommonResponse<IReadOnlyList<PickupRule>>>> GetPickupRules(
        [FromServices] IPickupRuleService ruleService,
        CancellationToken cancellationToken)
    {
        var rules = await ruleService.GetActiveRulesAsync(userContext.VendorId, cancellationToken);
        return Ok(new CommonResponse<IReadOnlyList<PickupRule>>
        {
            Success = true,
            StatusCode = StatusCodes.Status200OK,
            Message = rules.Count == 0 ? "No pickup rules are configured; the default pickup window applies." : "Pickup rules retrieved successfully.",
            Data = rules
        });
    }

    [HttpPost("availableCabListing")]
    public async Task<ActionResult<CommonResponse<PagedResult<AvailableCabListing>>>> GetAvailableCabListing(
        [FromBody] AvailableCabListingRequestDto request,
        CancellationToken cancellationToken)
    {
        // Validation, distance, trip mode and the listing procedure live in AvailableCabListingService
        // (shared with the lookup filter options); its errors are the same 400 responses as before.
        var outcome = await cabListingService.GetAsync(request, cancellationToken);
        if (!outcome.Succeeded)
        {
            return BadRequest(new CommonResponse<PagedResult<AvailableCabListing>>
            {
                Success = false,
                StatusCode = StatusCodes.Status400BadRequest,
                Message = outcome.ErrorMessage!,
                ErrorCode = outcome.ErrorCode
            });
        }

        var result = outcome.Result!;

        if (result.TotalItems == 0 || result.Items.Count == 0)
        {
            return NotFound(new CommonResponse<PagedResult<AvailableCabListing>>
            {
                Success = false,
                StatusCode = StatusCodes.Status200OK,
                Message = "No vehicles available for the selected locations and dates.",
                ErrorCode = "AVAILABLE_CAB_LISTINGS_NOT_FOUND",
                Data = result
            });
        }

        return Ok(new CommonResponse<PagedResult<AvailableCabListing>>
        {
            Success = true,
            StatusCode = StatusCodes.Status200OK,
            Message = "Available cab listings retrieved successfully.",
            Data = result
        });
    }
}
