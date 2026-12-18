using TaxHi.Application.Models;

namespace TaxHi.Application.Services;

public interface IVendorService
{
    Task<CommonResponse<VendorDetails>> GetVendorAsync(int? vendorId, CancellationToken cancellationToken = default);
}
