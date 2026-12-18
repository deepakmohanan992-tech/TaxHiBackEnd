using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;
using TaxHi.Infrastructure.Helpers;
using TaxHi.Infrastructure.Template;

namespace TaxHi.Infrastructure.Services;

/// <summary>
/// "New booking confirmed" WhatsApp template message to the vendor, through the same Chatico send-campaign API as the customer message.
/// Settings live in "ChaticoVendorWhatsApp" (Enabled, TemplateName, CampaignName); the gateway settings it does not set itself
/// (Url, AccessToken, Expire, AuthSignature, ScheduleTime, WebHookId, CountryCode, HttpTimeoutSeconds) come from "ChaticoWhatsApp".
/// Failures are logged and swallowed. The access token, auth signature and full mobile number are never logged.
/// </summary>
public sealed class VendorBookingWhatsAppService : IVendorBookingWhatsAppService
{
    public const string Section = "ChaticoVendorWhatsApp";
    private const string GatewaySection = BookingConfirmationWhatsAppService.Section;
    private const int MaxLoggedBodyLength = 300;
    private const string NotAvailable = "-";

    private readonly HttpClient _client;
    private readonly IConfiguration _configuration;
    private readonly ILogger<VendorBookingWhatsAppService> _logger;

    public VendorBookingWhatsAppService(HttpClient client, IConfiguration configuration, ILogger<VendorBookingWhatsAppService> logger)
    {
        _client = client;
        _configuration = configuration;
        _logger = logger;
        _client.Timeout = ApiSettings.HttpTimeout(configuration, GatewaySection);
    }

    public async Task<bool> SendBookingConfirmedAsync(BookingConfirmationEmailDto booking, CancellationToken cancellationToken = default)
    {
        var recipient = VendorRecipient(booking);
        var masked = MobileNumberHelper.MaskMobile(recipient);
        try
        {
            if (!_configuration.GetValue($"{Section}:Enabled", true))
            {
                _logger.LogWarning("Vendor WhatsApp is disabled; the new-booking message for booking {BookingNo} was not sent.", booking.BookingNo);
                return false;
            }
            if (new[] { "Url", "AccessToken", "Expire", "AuthSignature", "TemplateName" }.Any(key => Setting(_configuration, key).Length == 0))
            {
                _logger.LogWarning("Vendor booking WhatsApp is not configured (ChaticoVendorWhatsApp:TemplateName and the ChaticoWhatsApp gateway settings); booking {BookingNo} was not messaged to the vendor.", booking.BookingNo);
                return false;
            }
            if (recipient.Length == 0)
            {
                _logger.LogWarning("Vendor WhatsApp skipped for booking {BookingNo}: vendor {VendorId} has no mobile number on record.", booking.BookingNo, booking.VendorId);
                return false;
            }
            if (booking.PickupDateTime is null || string.IsNullOrWhiteSpace(booking.BookingNo))
            {
                _logger.LogWarning("Vendor WhatsApp skipped for booking {BookingId}: booking number or pickup time is missing.", booking.BookingId);
                return false;
            }

            var payload = BuildPayload(_configuration, booking, recipient);
            using var response = await _client.PostAsJsonAsync(Setting(_configuration, "Url"), payload, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode && !GatewayResponse.IndicatesFailure(body))
            {
                _logger.LogInformation("Chatico WhatsApp accepted the vendor message for booking {BookingNo} to {Mobile} (HTTP {StatusCode}), response {Body}.",
                    booking.BookingNo, masked, (int)response.StatusCode, Sanitize(body));
                return true;
            }

            _logger.LogError("Chatico WhatsApp rejected the vendor message for booking {BookingNo} to {Mobile}: HTTP {StatusCode}, response {Body}.",
                booking.BookingNo, masked, (int)response.StatusCode, Sanitize(body));
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError("Vendor WhatsApp failed for booking {BookingNo} to {Mobile}: {ErrorType}: {ErrorMessage}",
                booking.BookingNo, masked, ex.GetType().Name, Sanitize(ex.Message));
            return false;
        }
    }

    /// <summary>
    /// The vendor's WhatsApp number from the vendor master's ContactPersonMobile, digits only (country code kept as stored).
    /// A value with fewer than 10 digits is not a usable number and gives an empty result. If several numbers are stored
    /// (separated by , ; / or a new line) the first usable one is used.
    /// </summary>
    public static string VendorRecipient(BookingConfirmationEmailDto d)
    {
        foreach (var token in Regex.Split(d.ContactPersonMobile ?? string.Empty, @"[,;/\r\n]+"))
        {
            var digits = MobileNumberHelper.ToSmsRecipient(token);
            if (digits.Length >= 10) return digits;
        }
        return string.Empty;
    }

    /// <summary>
    /// The send-campaign JSON body. Variables, in order: {{1}} vendor name, {{2}} booking id, {{3}} trip type, {{4}} travel date,
    /// {{5}} pickup time, {{6}} pickup location, {{7}} drop location, {{8}} customer name, {{9}} customer number, {{10}} vehicle category.
    /// </summary>
    public static JsonObject BuildPayload(IConfiguration configuration, BookingConfirmationEmailDto d, string recipient)
    {
        var pickup = d.PickupDateTime;
        string[] values =
        [
            Clean(d.VendorName, "Partner"),
            Clean(d.BookingNo, NotAvailable),
            Clean(TripModes.DisplayName(d.TripType), "Cab"),
            MultiCityItinerary.IsMultiCity(d) && MultiCityItinerary.TravelDates(d) is { } travelDates ? travelDates : pickup?.ToString("d MMM yyyy", CultureInfo.InvariantCulture) ?? NotAvailable,
            pickup?.ToString("h:mm tt", CultureInfo.InvariantCulture) ?? NotAvailable,
            MultiCityItinerary.IsMultiCity(d) ? "FROM " + Clean(MultiCityItinerary.Origin(d), NotAvailable) : Clean(d.PickupLocation, Clean(d.PickupCity, NotAvailable)),
            // Local / package trips have no drop: say so instead of leaving the slot empty (WhatsApp rejects empty variables).
            MultiCityItinerary.IsMultiCity(d) ? Clean(MultiCityItinerary.Destination(d), "Not applicable") : Clean(d.DropLocation, Clean(d.DropCity, "Not applicable")),
            Clean(d.CustomerName, "Customer"),
            Clean(d.CustomerPhone, NotAvailable),
            Clean(d.CarType, NotAvailable),
        ];

        var variables = new JsonArray();
        foreach (var value in values) variables.Add(value);

        var expire = Setting(configuration, "Expire");
        return new JsonObject
        {
            ["accessToken"] = Setting(configuration, "AccessToken"),
            ["expire"] = long.TryParse(expire, NumberStyles.None, CultureInfo.InvariantCulture, out var expireNumber) ? expireNumber : expire,
            ["authSignature"] = Setting(configuration, "AuthSignature"),
            ["campaignName"] = Setting(configuration, "CampaignName"),
            ["templateName"] = Setting(configuration, "TemplateName"),
            ["recipient"] = recipient,
            ["scheduleTime"] = Setting(configuration, "ScheduleTime"),
            ["webHookId"] = Setting(configuration, "WebHookId"),
            ["countryCode"] = Setting(configuration, "CountryCode"),
            ["components"] = new JsonObject { ["body"] = new JsonObject { ["variables"] = variables } },
        };
    }

    /// <summary>The vendor section's value, else the customer WhatsApp section's (shared gateway credentials).</summary>
    private static string Setting(IConfiguration configuration, string key)
    {
        var own = (configuration[$"{Section}:{key}"] ?? string.Empty).Trim();
        return own.Length > 0 ? own : (configuration[$"{GatewaySection}:{key}"] ?? string.Empty).Trim();
    }

    // WhatsApp rejects newlines, tabs and empty variables, so whitespace is collapsed and blanks fall back.
    private static string Clean(string? value, string fallback)
    {
        var text = Regex.Replace(value ?? string.Empty, @"\s+", " ").Trim();
        return text.Length == 0 ? fallback : text;
    }

    private string Sanitize(string? text)
    {
        var value = text ?? string.Empty;
        foreach (var secret in new[] { Setting(_configuration, "AccessToken"), Setting(_configuration, "AuthSignature") })
            if (!string.IsNullOrWhiteSpace(secret))
                value = value.Replace(secret, "***", StringComparison.Ordinal);
        return value.Length > MaxLoggedBodyLength ? value[..MaxLoggedBodyLength] + "..." : value;
    }
}
