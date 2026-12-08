namespace TaxHi.Application.Models.Booking;

/// <summary>
/// Validation of a package selected on a booking. Pure: every authoritative value comes in as <c>rate</c>
/// (read from the database); the values the client sent are only compared against it.
/// </summary>
public static class LocalPackageRules
{
    private const decimal Tolerance = 0.01m;

    /// <summary>Oneway, RoundTrip and Local trips can carry a package; null when <paramref name="tripType"/> is none of them.</summary>
    public static string? NormalizeTripType(string? tripType) =>
        TripModes.Normalize(tripType?.Replace(" ", "").Replace("-", "").Replace("_", ""));

    /// <summary>
    /// True when the request selected a package that can apply to its trip type. Anything else (no package, an id that
    /// cannot be a package, Airport, ...) is an ordinary booking and goes through the existing logic untouched.
    /// </summary>
    public static bool IsPackageRequest(SaveBookingPaymentRequest r) =>
        r.LocalPackageId is > 0
        && NormalizeTripType(r.TripType) is TripModes.Oneway or TripModes.RoundTrip or TripModes.Local;

    /// <summary>Checks that need no database; only for a package request. Returns an error, or null.</summary>
    public static (string Message, string Code)? ValidateRequest(SaveBookingPaymentRequest r) =>
        IsPackageRequest(r) && (r.TotalCalculatedKm < 0 || r.PackageHours < 0 || r.PackageKms < 0 || r.PackageRate < 0)
            ? ("Package values are invalid.", "INVALID_PACKAGE")
            : null;

    /// <summary>Checks the request against the database package. Returns the validated package, or the error.</summary>
    public static (BookingPackageDto? Package, (string Message, string Code)? Error) ValidateAgainst(
        SaveBookingPaymentRequest r, LocalPackageRate? rate)
    {
        // No applicable package (unknown, inactive, or no active rate for this vendor + vehicle type): the booking is an
        // ordinary one, priced and validated by the existing logic, exactly as the cab listing falls back to the normal fare.
        if (rate is not { Status: "Valid", LocalPackageId: not null, PackageKms: not null, PackageRate: not null })
            return (null, null);

        var kms = rate.PackageKms.Value;
        var packageRate = rate.PackageRate.Value;
        var trip = NormalizeTripType(r.TripType);

        // Whatever package details the client sent must be the database's.
        if (r.PackageName is not null && !string.Equals(r.PackageName.Trim(), rate.PackageName?.Trim(), StringComparison.OrdinalIgnoreCase)
            || r.PackageHours is { } h && Math.Abs(h - (rate.PackageHours ?? 0)) > Tolerance
            || r.PackageKms is { } k && Math.Abs(k - kms) > Tolerance)
            return Fail("The package details do not match the selected package.", "PACKAGE_MISMATCH");
        if (r.PackageRate is { } pr && Math.Abs(pr - packageRate) > Tolerance)
            return Fail("The package rate does not match the selected package.", "PACKAGE_RATE_MISMATCH");

        // Oneway / RoundTrip: the package rate is only charged when the trip was within both package limits; otherwise the
        // booking carries the normal trip rate and is not a package booking (as the cab listing prices it).
        if (trip != TripModes.Local && Math.Abs(r.BaseFare - packageRate) > Tolerance)
            return (null, null);

        // The package rate is being charged, so the trip distance must be known and within the package km.
        if (r.TotalCalculatedKm is null && trip != TripModes.Local)
            return Fail("TotalCalculatedKm is required when the package rate is charged.", "TOTAL_CALCULATED_KM_REQUIRED");
        if (r.TotalCalculatedKm is { } km && Math.Round(km, 2) > kms)
            return Fail($"The trip distance ({Math.Round(km, 2):0.##} km) exceeds the selected package ({kms:0.##} km).", "PACKAGE_KMS_EXCEEDED");

        // The fare is never taken from the client: the GST must be the package rate's GST.
        if (trip != TripModes.Local && rate.GSTPercentage is { } gst
            && Math.Abs(r.GSTAmount - Math.Round(packageRate * gst / 100m, 2, MidpointRounding.AwayFromZero)) > Tolerance)
            return Fail("The GST amount does not match the selected package.", "PACKAGE_GST_MISMATCH");

        return (new BookingPackageDto
        {
            LocalPackageId = rate.LocalPackageId.Value,
            PackageName = rate.PackageName ?? string.Empty,
            PackageHours = rate.PackageHours ?? 0,
            PackageKms = kms,
            PackageRate = packageRate
        }, null);

        static (BookingPackageDto?, (string, string)?) Fail(string message, string code) => (null, (message, code));
    }
}
