using TaxHi.Application.Models;

namespace TaxHi.Application.Services;

public interface ILocalPackageService
{
    Task<CommonResponse<IReadOnlyList<SelectedItems>>> GetLocalPackagesAsync(
        int? vendorId,
        CancellationToken cancellationToken = default);
}
