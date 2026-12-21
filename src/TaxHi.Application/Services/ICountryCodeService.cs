using TaxHi.Application.Models;

namespace TaxHi.Application.Services;

/// <summary>
/// Phone country codes for country code selectors, from an external country data source (no database, no hard-coded
/// list). SelectedItems: Value = "India (+91)", India first, then by country name; Id is the 1-based list position.
/// </summary>
public interface ICountryCodeService
{
    Task<CommonResponse<IReadOnlyList<SelectedItems>>> GetCountryCodesAsync(CancellationToken cancellationToken = default);
}
