using System.Text.Json.Serialization;

namespace TaxHi.Application.Models.Booking;

/// <summary>The package a booking was made with. Always the database values, never the ones the client sent.</summary>
public sealed class BookingPackageDto
{
    public int LocalPackageId { get; set; }
    public string PackageName { get; set; } = string.Empty;
    public decimal PackageHours { get; set; }
    public decimal PackageKms { get; set; }
    public decimal PackageRate { get; set; }
    /// <summary>"{Hours} hrs | {Kms} km".</summary>
    public string PackageLabel => $"{PackageHours:0.##} hrs | {PackageKms:0.##} km";
}

/// <summary>Row of USP_GetBookingLocalPackages.</summary>
public sealed class BookingPackageRow
{
    public long BookingId { get; set; }
    public int LocalPackageId { get; set; }
    public string PackageName { get; set; } = string.Empty;
    public decimal PackageHours { get; set; }
    public decimal PackageKms { get; set; }
    public decimal PackageRate { get; set; }

    public BookingPackageDto ToDto() => new()
    {
        LocalPackageId = LocalPackageId,
        PackageName = PackageName,
        PackageHours = PackageHours,
        PackageKms = PackageKms,
        PackageRate = PackageRate
    };
}

/// <summary>Row of USP_GetLocalPackageRate: the authoritative package and rate for a vendor + vehicle category.</summary>
public sealed class LocalPackageRate
{
    /// <summary>Valid | PackageNotFound | PackageInactive | RateNotConfigured | RateInactive</summary>
    public string Status { get; set; } = string.Empty;
    public int? LocalPackageId { get; set; }
    public string? PackageName { get; set; }
    public decimal? PackageHours { get; set; }
    public decimal? PackageKms { get; set; }
    public decimal? PackageRate { get; set; }
    public decimal? GSTPercentage { get; set; }
    public decimal? RateIncGST { get; set; }
}
