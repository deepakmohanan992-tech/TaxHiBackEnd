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

    // Active airport terminals under the vendor's sector (popular first). The vendor comes from the vendorId
    // query parameter, read through IUserContext exactly like the lookup endpoints; paging/search from PaginationRequest.
    [HttpGet("airportTerminals")]
    public async Task<ActionResult<CommonResponse<PagedResult<AirportTerminalItem>>>> GetAirportTerminals(
        [FromQuery] PaginationRequest request,
        CancellationToken cancellationToken)
    {
        var response = await airportTerminalService.GetAirportTerminalsAsync(userContext.VendorId, request, cancellationToken);
        return StatusCode(response.StatusCode, response);
    }

    // Earliest pickup date/time for a pickup location, from its road distance to the vendor's nearest yard:
    // under 150 km -> now + 6 hours; 150 km or more -> the date two days from today. The vendor comes from the
    // vendorId query parameter through IUserContext, like the lookup endpoints.
    [HttpGet("pickupWindow")]
    public async Task<ActionResult<CommonResponse<PickupWindow>>> GetPickupWindow(
        [FromQuery] decimal? pickupLatitude,
        [FromQuery] decimal? pickupLongitude,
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

        var window = await pickupWindowService.GetPickupWindowAsync(userContext.VendorId, pickupLatitude.Value, pickupLongitude.Value, cancellationToken);
        return Ok(new CommonResponse<PickupWindow>
        {
            Success = true,
            StatusCode = StatusCodes.Status200OK,
            Message = "Pickup window retrieved successfully.",
            Data = window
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
