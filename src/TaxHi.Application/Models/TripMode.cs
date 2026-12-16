namespace TaxHi.Application.Models;

/// <summary>Trip modes accepted by availableCabListing. Local is reserved: it is accepted but keeps the legacy pricing.</summary>
public static class TripModes
{
    public const string Oneway = "Oneway";
    public const string RoundTrip = "RoundTrip";
    public const string Airport = "Airport";
    public const string Local = "Local";

    /// <summary>Several legs in one trip. The listing reuses the Oneway pricing over the whole journey; the legs are stored with the booking.</summary>
    public const string MultiCity = "MultiCity";

    /// <summary>Customer-facing text for a trip type in mail / WhatsApp / PDF: "MultiCity" reads "Multi City"; every other value is returned unchanged.</summary>
    public static string? DisplayName(string? tripType) =>
        Normalize(tripType) == MultiCity ? "Multi City" : tripType;

    public const string AirportPickup = "Pickup";
    public const string AirportDrop = "Drop";

    /// <summary>Canonical spelling of <paramref name="value"/>, or null when it is not a trip mode.</summary>
    public static string? Normalize(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "ONEWAY" => Oneway,
        "ROUNDTRIP" => RoundTrip,
        "AIRPORT" => Airport,
        "LOCAL" => Local,
        "MULTICITY" => MultiCity,
        _ => null
    };

    /// <summary>Modes whose fare is built from yard distances (Local is not one of them yet).</summary>
    public static bool UsesYardDistances(string? normalizedMode) => normalizedMode is Oneway or RoundTrip or Airport;

    public static string? NormalizeAirportDirection(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "PICKUP" => AirportPickup,
        "DROP" => AirportDrop,
        _ => null
    };
}
