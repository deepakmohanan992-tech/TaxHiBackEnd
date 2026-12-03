using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;
using TaxHi.Infrastructure.Helpers;

namespace TaxHi.Infrastructure.Services;

/// <summary>
/// Sends OTPs by SMS through the Chatico gateway (GET send-sms with every value in the query string).
/// Settings are read on use from the "ChaticoSms" section of appsettings.json / user-secrets / environment (ChaticoSms__AccessToken, ...).
/// Failures are logged and never thrown; SendAsync reports them by returning false so callers can answer OTP_SEND_FAILED.
/// The access token, auth signature and the request URL (which carries them) are never logged.
/// </summary>
public sealed class ChaticoOtpNotifier : IOtpNotifier
{
    public const string Section = "ChaticoSms";
    private const string OtpPlaceholder = "{#num#}";
    private const string CancellationOtpPlaceholder = "{#otp#}";
    private const string CancellationPrefix = "Cancellation";
    private const int MaxLoggedBodyLength = 300;

    private readonly HttpClient _client;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ChaticoOtpNotifier> _logger;

    public ChaticoOtpNotifier(HttpClient client, IConfiguration configuration, ILogger<ChaticoOtpNotifier> logger)
    {
        _client = client;
        _configuration = configuration;
        _logger = logger;
        _client.Timeout = ApiSettings.HttpTimeout(configuration, Section);
    }

    /// <summary>Booking cancellation OTPs (registered and guest) use their own DLT template; login and any other purpose keep the login template.</summary>
    public static bool IsCancellationPurpose(string? purpose) =>
        purpose is { Length: > 0 } && purpose.Contains("Cancellation", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// One setting. For the cancellation profile "Cancellation{key}" is read first; credentials and shared gateway values fall back to the login
    /// ones when it is empty, but the template id and message never do (a login template must not be used for a cancellation SMS).
    /// </summary>
    private static string Setting(IConfiguration configuration, string key, bool cancellation)
    {
        if (!cancellation) return Setting(configuration, key);
        var own = Setting(configuration, CancellationPrefix + key);
        return own.Length > 0 || key is "TemplateId" or "MessageTemplate" ? own : Setting(configuration, key);
    }

    private static string Setting(IConfiguration configuration, string key) =>
        (configuration[$"{Section}:{key}"] ?? string.Empty).Trim();

    public async Task<bool> SendAsync(string mobileNumber, string purpose, string otp, CancellationToken cancellationToken = default)
    {
        var recipient = MobileNumberHelper.ToSmsRecipient(mobileNumber);
        var masked = MobileNumberHelper.MaskMobile(recipient);
        var cancellation = IsCancellationPurpose(purpose);

        if (!_configuration.GetValue($"{Section}:Enabled", true))
        {
            _logger.LogWarning("Chatico SMS is disabled; the {Purpose} OTP for {Mobile} was not sent by SMS.", purpose, masked);
            return true; // SMS is deliberately switched off: nothing was attempted, so nothing failed
        }
        if (new[] { "AccessToken", "Expire", "AuthSignature", "BaseUrl", "TemplateId", "MessageTemplate" }.Any(key => Setting(_configuration, key, cancellation).Length == 0))
        {
            _logger.LogWarning("Chatico SMS is not configured (ChaticoSms:AccessToken, Expire, AuthSignature, BaseUrl, TemplateId, MessageTemplate, with a Cancellation prefix for cancellation OTPs); the {Purpose} OTP for {Mobile} was not sent by SMS.", purpose, masked);
            return false;
        }
        if (recipient.Length == 0)
        {
            _logger.LogWarning("The {Purpose} OTP was not sent by SMS: the mobile number has no digits.", purpose);
            return false;
        }

        try
        {
            using var response = await _client.GetAsync(BuildRequestUri(_configuration, recipient, otp, cancellation), cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode && !GatewayResponse.IndicatesFailure(body))
            {
                _logger.LogInformation("Chatico SMS accepted the {Purpose} OTP for {Mobile} (HTTP {StatusCode}), response {Body}.",
                    purpose, masked, (int)response.StatusCode, Sanitize(body, otp, cancellation));
                return true;
            }

            _logger.LogError("Chatico SMS rejected the {Purpose} OTP for {Mobile}: HTTP {StatusCode}, response {Body}.",
                purpose, masked, (int)response.StatusCode, Sanitize(body, otp, cancellation));
            return false;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError("Chatico SMS gateway timed out for the {Purpose} OTP to {Mobile}: {ErrorType}: {ErrorMessage}",
                purpose, masked, ex.GetType().Name, Sanitize(ex.Message, otp, cancellation));
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // the caller's request was aborted: let it unwind as before
        }
        catch (Exception ex)
        {
            // Only the type and message: HttpRequestException / timeout messages do not include the query string.
            _logger.LogError("Chatico SMS call failed for the {Purpose} OTP to {Mobile}: {ErrorType}: {ErrorMessage}",
                purpose, masked, ex.GetType().Name, Sanitize(ex.Message, otp, cancellation));
            return false;
        }
    }

    /// <summary>Builds the send-sms GET URL from the ChaticoSms settings. Every query value is URL-encoded; {#num#} (login) or {#otp#} (cancellation) in the template becomes the OTP.</summary>
    public static Uri BuildRequestUri(IConfiguration configuration, string recipient, string otp, bool cancellation = false)
    {
        var message = Setting(configuration, "MessageTemplate", cancellation)
            .Replace(OtpPlaceholder, otp, StringComparison.Ordinal).Replace(CancellationOtpPlaceholder, otp, StringComparison.Ordinal);
        var query = new (string Key, string Value)[]
        {
            ("accessToken", Setting(configuration, "AccessToken", cancellation)),
            ("expire", Setting(configuration, "Expire", cancellation)),
            ("authSignature", Setting(configuration, "AuthSignature", cancellation)),
            ("route", Setting(configuration, "Route", cancellation)),
            ("smsHeader", Setting(configuration, "SmsHeader", cancellation)),
            ("messageContent", message),
            ("recipients", recipient),
            ("contentType", Setting(configuration, "ContentType", cancellation)),
            ("entityId", Setting(configuration, "EntityId", cancellation)),
            ("templateId", Setting(configuration, "TemplateId", cancellation)),
            ("removeDuplicateNumbers", Setting(configuration, "RemoveDuplicateNumbers", cancellation)),
            ("flashSMS", Setting(configuration, "FlashSms", cancellation)),
        };

        var baseUrl = Setting(configuration, "BaseUrl");
        var builder = new StringBuilder(baseUrl.TrimEnd('?', '&'));
        var separator = baseUrl.Contains('?') ? '&' : '?';
        foreach (var (key, value) in query)
        {
            builder.Append(separator).Append(key).Append('=').Append(Uri.EscapeDataString(value.Trim()));
            separator = '&';
        }
        return new Uri(builder.ToString(), UriKind.Absolute);
    }

    private string Sanitize(string? text, string otp, bool cancellation)
    {
        var value = text ?? string.Empty;
        foreach (var secret in new[] { Setting(_configuration, "AccessToken", cancellation), Setting(_configuration, "AuthSignature", cancellation), otp })
            if (!string.IsNullOrWhiteSpace(secret))
                value = value.Replace(secret.Trim(), "***", StringComparison.Ordinal);
        return value.Length > MaxLoggedBodyLength ? value[..MaxLoggedBodyLength] + "..." : value;
    }
}
