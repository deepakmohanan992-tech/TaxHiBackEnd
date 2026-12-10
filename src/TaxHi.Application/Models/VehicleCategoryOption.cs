namespace TaxHi.Application.Models;

/// <summary>An active vehicle category (dbo.TransportVehicleCategory) with its seating capacity.</summary>
public sealed class VehicleCategoryOption
{
    public int VehicleCategoryId { get; init; }
    public string? VehicleCategoryName { get; init; }
    public int? SeatingCapacity { get; init; }
}
