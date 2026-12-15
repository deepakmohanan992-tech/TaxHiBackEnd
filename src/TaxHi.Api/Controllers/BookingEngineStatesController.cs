using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TaxHi.Application.Models;
using TaxHi.Application.Services;

namespace TaxHi.Api.Controllers;

/// <summary>
/// Read-only view of the states a vendor may operate in (TaxhiBEStatesForBookingEngine).
/// Rows are maintained manually in SQL Server; this API never inserts, updates or deletes them.
/// </summary>
[ApiController]
[Authorize]
[Route("api/admin/bookingEngineStates")]
public sealed class BookingEngineStatesController(IBookingEngineStateService service) : ControllerBase
{
    /// <summary>All states of the vendor (activeOnly=false, default) or only the active ones.</summary>
    [HttpGet]
    public async Task<ActionResult<CommonResponse<IReadOnlyList<BookingEngineState>>>> List(
        [FromQuery] int? vendorId, [FromQuery] bool activeOnly = false, CancellationToken cancellationToken = default)
    {
        var response = await service.GetStatesAsync(vendorId, activeOnly, cancellationToken);
        return StatusCode(response.StatusCode, response);
    }
}
