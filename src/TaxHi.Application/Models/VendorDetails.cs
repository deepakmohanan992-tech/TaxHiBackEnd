using System.Text.Json.Serialization;

namespace TaxHi.Application.Models;

/// <summary>Row of USP_GetVendorName (dbo.TransportVendorMaster + TaxhiBEVendorConfig) and the response of GET api/lookup/vendor.</summary>
public sealed class VendorDetails
{
    public int VendorId { get; init; }
    public string VendorName { get; init; } = string.Empty;

    /// <summary>dbo.TransportVendorMaster.ContactPersonMobile; null when the vendor has none.</summary>
    public string? VendorContactNumber { get; init; }

    /// <summary>dbo.TaxhiBEVendorConfig.LogFileName as stored; not sent to clients, which get <see cref="VendorLogoUrl"/>.</summary>
    [JsonIgnore]
    public string? LogFileName { get; init; }

    /// <summary>
    /// "VendorLogoBaseUrl" + <see cref="LogFileName"/>. Null when the vendor has no logo file (or no base URL is
    /// configured): the client then shows its default TaxHi logo.
    /// </summary>
    public string? VendorLogoUrl { get; set; }
}
