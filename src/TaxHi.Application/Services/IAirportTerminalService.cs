using TaxHi.Application.Models;

namespace TaxHi.Application.Services;

public interface IAirportTerminalService
{
    /// <summary>Paginated, searchable active airport terminals assigned to the given vendor's active vehicles, each once.</summary>
    Task<CommonResponse<PagedResult<AirportTerminalItem>>> GetAirportTerminalsAsync(
        int? vendorId,
        PaginationRequest request,
        CancellationToken cancellationToken = default);
}
