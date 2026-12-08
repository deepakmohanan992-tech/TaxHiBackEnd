using System.ComponentModel;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TaxHi.Application.Enums;
using TaxHi.Application.Models;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;

namespace TaxHi.Api.Controllers;

[ApiController]
[Route("api/lookup")]
public sealed class LookupController(
    ILookupRepository lookupRepository,
    IUserContext userContext,
    IVendorService vendorService,
    ILocalPackageService localPackageService) : ControllerBase
{
    /// <summary>Active local packages the current vendor (vendorId from the user context) offers, ordered by SortOrder.</summary>
    [HttpGet("localPackages")]
    public async Task<ActionResult<CommonResponse<IReadOnlyList<SelectedItems>>>> GetLocalPackages(
        CancellationToken cancellationToken)
    {
        var response = await localPackageService.GetLocalPackagesAsync(26, cancellationToken);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>Vendor name for the current request's vendor (the vendorId from the user context, not a parameter).</summary>
    [AllowAnonymous]
    [HttpGet("vendorName")]
    public async Task<ActionResult<CommonResponse<VendorDetails>>> GetVendorName(CancellationToken cancellationToken)
    {
        var response = await vendorService.GetVendorNameAsync(userContext.VendorId, cancellationToken);
        return StatusCode(response.StatusCode, response);
    }

    [HttpGet("vehicleTypes")]
    public async Task<ActionResult<CommonResponse<IReadOnlyList<SelectedItems>>>> GetVehicleTypes(
        CancellationToken cancellationToken)
    {
        var vehicleTypes = await lookupRepository.GetVehicleTypesAsync(userContext.VendorId, cancellationToken);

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

    [HttpGet("seatingCapacity")]
    public async Task<ActionResult<CommonResponse<IReadOnlyList<SelectedItems>>>> GetSeatingCapacity(
        CancellationToken cancellationToken)
    {
        var seatingCapacity = await lookupRepository.GetSeatingCapacityAsync(userContext.VendorId, cancellationToken);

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
