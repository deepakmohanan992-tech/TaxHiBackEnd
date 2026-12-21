using System.ComponentModel;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TaxHi.Application.Enums;
using TaxHi.Application.Models;
using TaxHi.Application.Services;

namespace TaxHi.Api.Controllers;

[ApiController]
[Route("api/lookup")]
public sealed class LookupController(
    IVehicleFilterOptionsService filterOptionsService,
    IUserContext userContext,
    IVendorService vendorService,
    ILocalPackageService localPackageService) : ControllerBase
{
    /// <summary>Active local packages the current vendor (vendorId from the user context) offers, ordered by SortOrder.</summary>
    [HttpGet("localPackages")]
    public async Task<ActionResult<CommonResponse<IReadOnlyList<SelectedItems>>>> GetLocalPackages(
        CancellationToken cancellationToken)
    {
        var response = await localPackageService.GetLocalPackagesAsync(userContext.VendorId, cancellationToken);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>
    /// Name and logo URL (null when the vendor has none) of the current request's vendor (the vendorId from the user
    /// context, not a parameter).
    /// </summary>
    [AllowAnonymous]
    [HttpGet("vendor")]
    public async Task<ActionResult<CommonResponse<VendorDetails>>> GetVendor(CancellationToken cancellationToken)
    {
        var response = await vendorService.GetVendorAsync(userContext.VendorId, cancellationToken);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>
    /// Active states (name and optional bounds) the current vendor may operate in. An empty list means the vendor is
    /// unrestricted, so this is always a 200 and the UI simply skips state filtering.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("allowedStates")]
    public async Task<ActionResult<CommonResponse<IReadOnlyList<BookingEngineState>>>> GetAllowedStates(
        [FromServices] IBookingEngineStateService stateService,
        CancellationToken cancellationToken)
    {
        var response = await stateService.GetStatesAsync(userContext.VendorId, activeOnly: true, cancellationToken);
        return StatusCode(response.StatusCode, response);
    }

    // Vehicle types / seating capacity filter options.
    // Without a listing query (no pickup and drop) they are the vendor's full lists, exactly as before.
    // With one (the same fields as POST api/search/availableCabListing, as query string on GET or as body on POST)
    // they are limited to the vehicles that query lists: vehicle types ignore the VehicleType filter and seating
    // capacities ignore the Seats filter, every other filter applies. Response shape, codes and order are unchanged.
    [HttpGet("vehicleTypes")]
    public Task<ActionResult<CommonResponse<IReadOnlyList<SelectedItems>>>> GetVehicleTypes(
        [FromQuery] AvailableCabListingRequestDto? listingRequest,
        CancellationToken cancellationToken) =>
        VehicleTypesAsync(listingRequest, cancellationToken);

    [HttpPost("vehicleTypes")]
    public Task<ActionResult<CommonResponse<IReadOnlyList<SelectedItems>>>> GetVehicleTypesForListing(
        [FromBody] AvailableCabListingRequestDto? listingRequest,
        CancellationToken cancellationToken) =>
        VehicleTypesAsync(listingRequest, cancellationToken);

    [HttpGet("seatingCapacity")]
    public Task<ActionResult<CommonResponse<IReadOnlyList<SelectedItems>>>> GetSeatingCapacity(
        [FromQuery] AvailableCabListingRequestDto? listingRequest,
        CancellationToken cancellationToken) =>
        SeatingCapacityAsync(listingRequest, cancellationToken);

    [HttpPost("seatingCapacity")]
    public Task<ActionResult<CommonResponse<IReadOnlyList<SelectedItems>>>> GetSeatingCapacityForListing(
        [FromBody] AvailableCabListingRequestDto? listingRequest,
        CancellationToken cancellationToken) =>
        SeatingCapacityAsync(listingRequest, cancellationToken);

    private async Task<ActionResult<CommonResponse<IReadOnlyList<SelectedItems>>>> VehicleTypesAsync(
        AvailableCabListingRequestDto? listingRequest,
        CancellationToken cancellationToken)
    {
        var vehicleTypes = await filterOptionsService.GetVehicleTypesAsync(userContext.VendorId, listingRequest, cancellationToken) ?? [];

        if (vehicleTypes.Count == 0)
        {
            return NotFound(new CommonResponse<IReadOnlyList<SelectedItems>>
            {
                Success = false,
                StatusCode = StatusCodes.Status200OK,
                Message = "No vehicle types found.",
                ErrorCode = "VEHICLE_TYPES_NOT_FOUND",
                Data = vehicleTypes
            });
        }

        return Ok(new CommonResponse<IReadOnlyList<SelectedItems>>
        {
            Success = true,
            StatusCode = StatusCodes.Status200OK,
            Message = "Vehicle types retrieved successfully.",
            Data = vehicleTypes
        });
    }

    private async Task<ActionResult<CommonResponse<IReadOnlyList<SelectedItems>>>> SeatingCapacityAsync(
        AvailableCabListingRequestDto? listingRequest,
        CancellationToken cancellationToken)
    {
        var seatingCapacity = await filterOptionsService.GetSeatingCapacityAsync(userContext.VendorId, listingRequest, cancellationToken) ?? [];

        if (seatingCapacity.Count == 0)
        {
            return NotFound(new CommonResponse<IReadOnlyList<SelectedItems>>
            {
                Success = false,
                StatusCode = StatusCodes.Status200OK,
                Message = "No seating capacity values found.",
                ErrorCode = "SEATING_CAPACITY_NOT_FOUND",
                Data = seatingCapacity
            });
        }

        return Ok(new CommonResponse<IReadOnlyList<SelectedItems>>
        {
            Success = true,
            StatusCode = StatusCodes.Status200OK,
            Message = "Seating capacity values retrieved successfully.",
            Data = seatingCapacity
        });
    }

    /// <summary>Fuel type filter options for the cab listing (FuelTypeMaster). Id is sent back as FuelTypeId.</summary>
    [HttpGet("fuelTypes")]
    public async Task<ActionResult<CommonResponse<IReadOnlyList<SelectedItems>>>> GetFuelTypes(CancellationToken cancellationToken)
    {
        var fuelTypes = await filterOptionsService.GetFuelTypesAsync(cancellationToken) ?? [];

        if (fuelTypes.Count == 0)
        {
            return NotFound(new CommonResponse<IReadOnlyList<SelectedItems>>
            {
                Success = false,
                StatusCode = StatusCodes.Status200OK,
                Message = "No fuel types found.",
                ErrorCode = "FUEL_TYPES_NOT_FOUND",
                Data = fuelTypes
            });
        }

        return Ok(new CommonResponse<IReadOnlyList<SelectedItems>>
        {
            Success = true,
            StatusCode = StatusCodes.Status200OK,
            Message = "Fuel types retrieved successfully.",
            Data = fuelTypes
        });
    }

    /// <summary>
    /// Phone country codes for country code selectors, from the external source in CountryCodesApi (no database):
    /// Value = "India (+91)", India first, then by country name. Cached; 503 only when the source has never answered.
    /// Anonymous, because the OTP login form needs it before sign-in.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("countryCodes")]
    public async Task<ActionResult<CommonResponse<IReadOnlyList<SelectedItems>>>> GetCountryCodes(
        [FromServices] ICountryCodeService countryCodeService,
        CancellationToken cancellationToken)
    {
        var response = await countryCodeService.GetCountryCodesAsync(cancellationToken);
        return StatusCode(response.StatusCode, response);
    }

    [HttpGet("recommended")]
    public ActionResult<CommonResponse<IReadOnlyList<SelectedItems>>> GetRecommended()
    {
        var recommended = Enum.GetValues<Recommended>()
            .Select(option => new SelectedItems
            {
                Id = (int)option,
                Value = typeof(Recommended)
                    .GetMember(option.ToString())[0]
                    .GetCustomAttribute<DescriptionAttribute>()?.Description
                    ?? option.ToString()
            })
            .ToList();

        return Ok(new CommonResponse<IReadOnlyList<SelectedItems>>
        {
            Success = true,
            StatusCode = StatusCodes.Status200OK,
            Message = "Recommended options retrieved successfully.",
            Data = recommended
        });
    }
}
