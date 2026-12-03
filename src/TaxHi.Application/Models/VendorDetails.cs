namespace TaxHi.Application.Models;

/// <summary>Row of USP_GetVendorName (dbo.TransportVendorMaster) and the response of GET api/lookup/vendorName.</summary>
public sealed class VendorDetails
{
    public int VendorId { get; init; }
    public string VendorName { get; init; } = string.Empty;
}
