using System.Globalization;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;
using TaxHi.Infrastructure.Helpers;

namespace TaxHi.Infrastructure.Services;

/// <summary>
/// "Booking confirmed" SMS through the Chatico gateway, using its own DLT template (ChaticoSms:BookingConfirmation* settings).
/// Access token, expiry and signature fall back to the login ones when no BookingConfirmation* value is set; the template id and
/// message never do. Failures are logged and swallowed. Secrets, the request URL and the full mobile number are never logged.
/// </summary>
public sealed class BookingConfirmationSmsService : IBookingConfirmationSmsService
{
    private const string Section = ChaticoOtpNotifier.Section;
    private const string Prefix = "BookingConfirmation";
    private const int MaxLoggedBodyLength = 300;

    private readonly HttpClient _client;
    private readonly IConfiguration _configuration;
    private readonly ILogger<BookingConfirmationSmsService> _logger;

    public BookingConfirmationSmsService(HttpClient client, IConfiguration configuration, ILogger<BookingConfirmationSmsService> logger)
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
                _logger.LogWarning("Chatico SMS is disabled; the confirmation SMS for booking {BookingNo} was not sent.", booking.BookingNo);
                return false;
            }
            if (new[] { "AccessToken", "Expire", "AuthSignature", "BaseUrl", "TemplateId", "MessageTemplate" }.Any(key => Setting(_configuration, key).Length == 0))
            {
                _logger.LogWarning("Booking confirmation SMS is not configured (ChaticoSms: BookingConfirmationTemplateId, BookingConfirmationMessageTemplate and the gateway credentials); booking {BookingNo} was not texted.", booking.BookingNo);
                return false;
            }
            if (recipient.Length == 0)
            {
                _logger.LogWarning("Confirmation SMS skipped for booking {BookingNo}: the customer has no mobile number.", booking.BookingNo);
                return false;
            }
            if (booking.PickupDateTime is null || string.IsNullOrWhiteSpace(booking.BookingNo))
            {
                _logger.LogWarning("Confirmation SMS skipped for booking {BookingId}: booking number or pickup time is missing.", booking.BookingId);
                return false;
            }

            var uri = BuildRequestUri(_configuration, recipient, BuildMessage(_configuration, booking));
            using var response = await _client.GetAsync(uri, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation("Chatico SMS accepted the confirmation SMS for booking {BookingNo} to {Mobile} (HTTP {StatusCode}), response {Body}.",
                    booking.BookingNo, masked, (int)response.StatusCode, Sanitize(body));
                return true;
            }

            _logger.LogError("Chatico SMS rejected the confirmation SMS for booking {BookingNo} to {Mobile}: HTTP {StatusCode}, response {Body}.",
                booking.BookingNo, masked, (int)response.StatusCode, Sanitize(body));
            return false;
        }
        catch (Exception ex)
        {
            // Only the type and message: HttpRequestException / timeout messages do not include the query string.
            _logger.LogError("Confirmation SMS failed for booking {BookingNo} to {Mobile}: {ErrorType}: {ErrorMessage}",
                booking.BookingNo, masked, ex.GetType().Name, Sanitize(ex.Message));
            return false;
        }
    }

    /// <summary>Fills the DLT template. {#hour#} comes from ChaticoSms:BookingConfirmationDriverDetailsHours (default 1).</summary>
    public static string BuildMessage(IConfiguration configuration, BookingConfirmationEmailDto d)
    {
        var pickup = d.PickupDateTime;
        var hours = configuration.GetValue<int?>($"{Section}:{Prefix}DriverDetailsHours") is > 0 and var h ? h : 1;
        var values = new Dictionary<string, string>
        {
            ["{#content#}"] = Or(d.CustomerName, "Customer"),
            ["{#trip_type#}"] = Or(d.TripType, "Cab"),
            ["{#booking_id#}"] = (d.BookingNo ?? string.Empty).Trim(),
            ["{#pickup_time#}"] = pickup?.ToString("h:mm tt", CultureInfo.InvariantCulture) ?? "",
            ["{#pickup_date#}"] = pickup?.ToString("d MMM yyyy", CultureInfo.InvariantCulture) ?? "",
            ["{#pickup_location#}"] = Or(d.PickupLocation, Or(d.PickupCity, "your pickup location")),
            ["{#hour#}"] = hours.ToString(CultureInfo.InvariantCulture),
        };

        var message = Setting(configuration, "MessageTemplate");
        foreach (var (placeholder, value) in values)
            message = message.Replace(placeholder, value, StringComparison.Ordinal);
        return message;
    }

    /// <summary>Builds the send-sms GET URL. Every value, newlines included, is URL-encoded.</summary>
    public static Uri BuildRequestUri(IConfiguration configuration, string recipient, string message)
    {
        var query = new (string Key, string Value)[]
        {
            ("accessToken", Setting(configuration, "AccessToken")),
            ("expire", Setting(configuration, "Expire")),
            ("authSignature", Setting(configuration, "AuthSignature")),
            ("route", Setting(configuration, "Route")),
            ("smsHeader", Setting(configuration, "SmsHeader")),
            ("messageContent", message),
            ("recipients", recipient),
            ("contentType", Setting(configuration, "ContentType")),
            ("entityId", Setting(configuration, "EntityId")),
            ("templateId", Setting(configuration, "TemplateId")),
            ("removeDuplicateNumbers", Setting(configuration, "RemoveDuplicateNumbers")),
            ("flashSMS", Setting(configuration, "FlashSms")),
        };

        var baseUrl = Raw(configuration, "BaseUrl");
        var builder = new StringBuilder(baseUrl.TrimEnd('?', '&'));
        var separator = baseUrl.Contains('?') ? '&' : '?';
        foreach (var (key, value) in query)
        {
            builder.Append(separator).Append(key).Append('=').Append(Uri.EscapeDataString(value.Trim()));
            separator = '&';
        }
        return new Uri(builder.ToString(), UriKind.Absolute);
    }

    private static string Raw(IConfiguration configuration, string key) => (configuration[$"{Section}:{key}"] ?? string.Empty).Trim();

    /// <summary>BookingConfirmation{key} first; everything except the template id and message falls back to the shared/login value.</summary>
    private static string Setting(IConfiguration configuration, string key)
    {
        var own = Raw(configuration, Prefix + key);
        return own.Length > 0 || key is "TemplateId" or "MessageTemplate" ? own : Raw(configuration, key);
    }

    private static string Or(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private string Sanitize(string? text)
    {
        var value = text ?? string.Empty;
        foreach (var secret in new[] { Setting(_configuration, "AccessToken"), Setting(_configuration, "AuthSignature") })
            if (!string.IsNullOrWhiteSpace(secret))
                value = value.Replace(secret, "***", StringComparison.Ordinal);
        return value.Length > MaxLoggedBodyLength ? value[..MaxLoggedBodyLength] + "..." : value;
    }
}
