using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;
using TaxHi.Infrastructure.Helpers;

namespace TaxHi.Infrastructure.Services;

/// <summary>
/// "Booking confirmed" WhatsApp template message through the Chatico send-campaign API (POST, JSON), configured in the
/// "ChaticoWhatsApp" section. Failures are logged and swallowed. The access token, auth signature and full mobile number are never logged.
/// </summary>
public sealed class BookingConfirmationWhatsAppService : IBookingConfirmationWhatsAppService
{
    public const string Section = "ChaticoWhatsApp";
    private const int MaxLoggedBodyLength = 300;

    /// <summary>Positional order of the template's body variables ({{1}}, {{2}}, ...), unless ChaticoWhatsApp:BodyVariableOrder overrides it.</summary>
    public static readonly string[] DefaultVariableOrder =
        ["customer_name", "booking_id", "hour", "pickup_date", "pickup_time", "trip_type", "pickup_location"];

    private readonly HttpClient _client;
    private readonly IConfiguration _configuration;
    private readonly ILogger<BookingConfirmationWhatsAppService> _logger;

    public BookingConfirmationWhatsAppService(HttpClient client, IConfiguration configuration, ILogger<BookingConfirmationWhatsAppService> logger)
    {
        _client = client;
        _configuration = configuration;
        _logger = logger;
        _client.Timeout = ApiSettings.HttpTimeout(configuration, Section);
    }

    public async Task<bool> SendBookingConfirmedAsync(BookingConfirmationEmailDto booking, CancellationToken cancellationToken = default)
    {
        var recipient = MobileNumberHelper.ToSmsRecipient(booking.CustomerPhone);
        var masked = MobileNumberHelper.MaskMobile(recipient);
        try
        {
            if (!_configuration.GetValue($"{Section}:Enabled", true))
            {
                _logger.LogWarning("Chatico WhatsApp is disabled; the confirmation message for booking {BookingNo} was not sent.", booking.BookingNo);
                return false;
            }
            if (new[] { "Url", "AccessToken", "Expire", "AuthSignature", "TemplateName" }.Any(key => Setting(_configuration, key).Length == 0))
            {
                _logger.LogWarning("Booking confirmation WhatsApp is not configured (ChaticoWhatsApp: Url, AccessToken, Expire, AuthSignature, TemplateName); booking {BookingNo} was not messaged.", booking.BookingNo);
                return false;
            }
            if (recipient.Length == 0)
            {
                _logger.LogWarning("Confirmation WhatsApp skipped for booking {BookingNo}: the customer has no mobile number.", booking.BookingNo);
                return false;
            }
            if (booking.PickupDateTime is null || string.IsNullOrWhiteSpace(booking.BookingNo))
            {
                _logger.LogWarning("Confirmation WhatsApp skipped for booking {BookingId}: booking number or pickup time is missing.", booking.BookingId);
                return false;
            }

            var payload = BuildPayload(_configuration, booking, recipient);
            using var response = await _client.PostAsJsonAsync(Setting(_configuration, "Url"), payload, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode && !GatewayResponse.IndicatesFailure(body))
            {
                _logger.LogInformation("Chatico WhatsApp accepted the confirmation message for booking {BookingNo} to {Mobile} (HTTP {StatusCode}), response {Body}.",
                    booking.BookingNo, masked, (int)response.StatusCode, Sanitize(body));
                return true;
            }

            _logger.LogError("Chatico WhatsApp rejected the confirmation message for booking {BookingNo} to {Mobile}: HTTP {StatusCode}, response {Body}.",
                booking.BookingNo, masked, (int)response.StatusCode, Sanitize(body));
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError("Confirmation WhatsApp failed for booking {BookingNo} to {Mobile}: {ErrorType}: {ErrorMessage}",
                booking.BookingNo, masked, ex.GetType().Name, Sanitize(ex.Message));
            return false;
        }
    }

    /// <summary>The send-campaign JSON body. Unknown names in BodyVariableOrder are rejected so a typo cannot silently shift variables.</summary>
    public static JsonObject BuildPayload(IConfiguration configuration, BookingConfirmationEmailDto d, string recipient)
    {
        var pickup = d.PickupDateTime;
        var hours = configuration.GetValue<int?>($"{Section}:DriverDetailsHours") is > 0 and var h ? h : 1;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["customer_name"] = Or(d.CustomerName, "Customer"),
            ["booking_id"] = (d.BookingNo ?? string.Empty).Trim(),
            ["hour"] = hours.ToString(CultureInfo.InvariantCulture),
            ["pickup_date"] = pickup?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? "",
            ["pickup_time"] = pickup?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "",
            ["trip_type"] = FormatTripType(d.TripType),
            ["pickup_location"] = FormatLocation(d),
        };

        var order = configuration.GetSection($"{Section}:BodyVariableOrder").Get<string[]>() is { Length: > 0 } configured ? configured : DefaultVariableOrder;
        var variables = new JsonArray();
        foreach (var name in order)
        {
            if (!values.TryGetValue(name.Trim(), out var value))
                throw new InvalidOperationException($"ChaticoWhatsApp:BodyVariableOrder contains an unknown variable '{name}'.");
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

    private static string Setting(IConfiguration configuration, string key) => (configuration[$"{Section}:{key}"] ?? string.Empty).Trim();

    private static string Or(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string FormatTripType(string? tripType)
    {
        var value = Or(tripType, "Cab").ToLowerInvariant();
        return value.Replace(" ", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal)
            .Replace("_", "", StringComparison.Ordinal)
            .Replace("drop", "", StringComparison.Ordinal);
    }

    private static string FormatLocation(BookingConfirmationEmailDto booking) =>
        Or(booking.PickupCity, Or(booking.PickupLocation, "your pickup location")).ToLowerInvariant();

    private string Sanitize(string? text)
    {
        var value = text ?? string.Empty;
        foreach (var secret in new[] { Setting(_configuration, "AccessToken"), Setting(_configuration, "AuthSignature") })
            if (!string.IsNullOrWhiteSpace(secret))
                value = value.Replace(secret, "***", StringComparison.Ordinal);
        return value.Length > MaxLoggedBodyLength ? value[..MaxLoggedBodyLength] + "..." : value;
    }
}
