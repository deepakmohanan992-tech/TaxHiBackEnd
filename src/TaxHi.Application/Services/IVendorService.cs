using TaxHi.Application.Models;

namespace TaxHi.Application.Services;

public interface IVendorService
{
    Task<CommonResponse<VendorDetails>> GetVendorNameAsync(int? vendorId, CancellationToken cancellationToken = default);
}
