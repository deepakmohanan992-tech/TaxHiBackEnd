using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;
using TaxHi.Infrastructure.Helpers;
using TaxHi.Infrastructure.Template;

namespace TaxHi.Infrastructure.Services;

/// <summary>
/// "Booking cancelled" WhatsApp template message to the customer, through the same Chatico send-campaign API as the confirmation.
/// Settings live in "ChaticoCancellationWhatsApp"; the gateway settings it does not set itself (Url, AccessToken, Expire,
/// AuthSignature, ...) come from "ChaticoWhatsApp". TemplateName never falls back: while it is empty nothing is sent.
/// Failures are logged and swallowed. The access token, auth signature and full mobile number are never logged.
/// </summary>
public sealed class BookingCancellationWhatsAppService : IBookingCancellationWhatsAppService
{
    public const string Section = "ChaticoCancellationWhatsApp";
    private const string GatewaySection = BookingConfirmationWhatsAppService.Section;
    private const string NotAvailable = "Not available";
    private const int MaxLocationLength = 150;
    private const int MaxLoggedBodyLength = 300;

    private readonly HttpClient _client;
    private readonly IConfiguration _configuration;
    private readonly ILogger<BookingCancellationWhatsAppService> _logger;

    public BookingCancellationWhatsAppService(HttpClient client, IConfiguration configuration, ILogger<BookingCancellationWhatsAppService> logger)
    {
        _client = client;
        _configuration = configuration;
        _logger = logger;
        _client.Timeout = ApiSettings.HttpTimeout(configuration, GatewaySection);
    }

    public async Task<bool> SendBookingCancelledAsync(BookingConfirmationEmailDto booking, CancellationToken cancellationToken = default)
    {
        var masked = string.Empty;
        try
        {
            if (!_configuration.GetValue($"{Section}:Enabled", true) || (_configuration[$"{Section}:TemplateName"] ?? string.Empty).Trim().Length == 0)
            {
                _logger.LogInformation("Cancellation WhatsApp is off (ChaticoCancellationWhatsApp: Enabled, TemplateName); booking {BookingNo} was not messaged.", booking.BookingNo);
                return false;
            }
            if (new[] { "Url", "AccessToken", "Expire", "AuthSignature" }.Any(key => Setting(_configuration, key).Length == 0))
            {
                _logger.LogWarning("Cancellation WhatsApp is not configured (ChaticoWhatsApp gateway settings); booking {BookingNo} was not messaged.", booking.BookingNo);
                return false;
            }
            if (Setting(_configuration, "RefundWorkingDays").Length == 0 || !_configuration.GetSection($"{Section}:BodyVariableOrder").GetChildren().Any())
            {
                _logger.LogWarning("Cancellation WhatsApp is not configured (ChaticoCancellationWhatsApp: RefundWorkingDays, BodyVariableOrder); booking {BookingNo} was not messaged.", booking.BookingNo);
                return false;
            }
            var recipient = MobileNumberHelper.ToSmsRecipient(booking.CustomerPhone);
            masked = MobileNumberHelper.MaskMobile(recipient);
            if (recipient.Length == 0)
            {
                _logger.LogWarning("Cancellation WhatsApp skipped for booking {BookingNo}: the customer has no mobile number.", booking.BookingNo);
                return false;
            }

            var payload = BuildPayload(_configuration, booking, recipient);
            using var response = await _client.PostAsJsonAsync(Setting(_configuration, "Url"), payload, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode && !GatewayResponse.IndicatesFailure(body))
            {
                _logger.LogInformation("Chatico WhatsApp accepted the cancellation message for booking {BookingNo} to {Mobile} (HTTP {StatusCode}), response {Body}.",
                    booking.BookingNo, masked, (int)response.StatusCode, Sanitize(body));
                return true;
            }

            _logger.LogError("Chatico WhatsApp rejected the cancellation message for booking {BookingNo} to {Mobile}: HTTP {StatusCode}, response {Body}.",
                booking.BookingNo, masked, (int)response.StatusCode, Sanitize(body));
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError("Cancellation WhatsApp failed for booking {BookingNo} to {Mobile}: {ErrorType}: {ErrorMessage}",
                booking.BookingNo, masked, ex.GetType().Name, Sanitize(ex.Message));
            return false;
        }
    }

    /// <summary>The send-campaign JSON body. The variable order is BodyVariableOrder; unknown names are rejected so a typo cannot silently shift variables.</summary>
    public static JsonObject BuildPayload(IConfiguration configuration, BookingConfirmationEmailDto d, string recipient)
    {
        var values = BuildValues(configuration, d);
        var order = configuration.GetSection($"{Section}:BodyVariableOrder").Get<string[]>() ?? [];
        var variables = new JsonArray();
        foreach (var name in order)
        {
            if (!values.TryGetValue(name.Trim(), out var value))
                throw new InvalidOperationException($"{Section}:BodyVariableOrder contains an unknown variable '{name}'.");
            variables.Add(value);
        }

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

    /// <summary>The named template variables. Every value is a single non-empty line.</summary>
    private static Dictionary<string, string> BuildValues(IConfiguration configuration, BookingConfirmationEmailDto d)
    {
        var multiCity = MultiCityItinerary.IsMultiCity(d);
        var bookingNo = Clean(d.BookingNo);
        var prefix = configuration[$"{Section}:BookingIdPrefix"] ?? configuration[$"{GatewaySection}:BookingIdPrefix"] ?? string.Empty;
        var travelDate = (multiCity ? MultiCityItinerary.TravelDates(d) : null)
            ?? d.PickupDateTime?.ToString("d MMM yyyy", CultureInfo.InvariantCulture);

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["customer_name"] = FirstOf(d.CustomerName) ?? "Customer",
            ["booking_id"] = bookingNo.Length == 0 ? NotAvailable : Clean(prefix + bookingNo),
            ["travel_date"] = FirstOf(travelDate) ?? NotAvailable,
            ["pickup_location"] = Shorten(FirstOf(multiCity ? MultiCityItinerary.Origin(d) : null, d.PickupLocation, d.PickupCity) ?? NotAvailable),
            // Local / package trips have no drop.
            ["drop_location"] = Shorten(FirstOf(multiCity ? MultiCityItinerary.Destination(d) : null, d.DropLocation, d.DropCity) ?? "Not applicable"),
            ["support_contact"] = SupportContact(configuration, d),
            ["refund_days"] = FirstOf(configuration[$"{Section}:RefundWorkingDays"]) ?? string.Empty,
        };
    }

    /// <summary>The configured contact, else this booking's vendor (mobile, then email), else the helpline.</summary>
    private static string SupportContact(IConfiguration configuration, BookingConfirmationEmailDto d) =>
        FirstOf(
            configuration[$"{Section}:SupportContact"],
            VendorBookingWhatsAppService.VendorRecipient(d),
            d.ContactPersonEmail?.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(),
            configuration["BookingEmail:HelplinePhone"],
            configuration["Invoice:SupportPhone"],
            configuration["BookingEmail:HelplineEmail"],
            configuration["Invoice:SupportEmail"])
        ?? "our support team";

    private static string? FirstOf(params string?[] values) => values.Select(Clean).FirstOrDefault(v => v.Length > 0);

    // WhatsApp rejects newlines, tabs, runs of spaces and empty variables.
    private static string Clean(string? value) => Regex.Replace(value ?? string.Empty, @"\s+", " ").Trim();

    // The whole message body is capped by WhatsApp, so very long addresses are cut.
    private static string Shorten(string value) =>
        value.Length <= MaxLocationLength ? value : value[..(MaxLocationLength - 3)].TrimEnd() + "...";

    /// <summary>This section's value, else the customer WhatsApp section's (shared gateway credentials).</summary>
    private static string Setting(IConfiguration configuration, string key)
    {
        var own = (configuration[$"{Section}:{key}"] ?? string.Empty).Trim();
        return own.Length > 0 || key == "TemplateName" ? own : (configuration[$"{GatewaySection}:{key}"] ?? string.Empty).Trim();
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
