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
/// Failures are logged and swallowed so the OTP endpoints keep their existing status codes and responses.
/// The access token, auth signature and the request URL (which carries them) are never logged.
/// </summary>
public sealed class ChaticoOtpNotifier : IOtpNotifier
{
    public const string Section = "ChaticoSms";
    private const string OtpPlaceholder = "{#num#}";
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

    private static string Setting(IConfiguration configuration, string key) =>
        (configuration[$"{Section}:{key}"] ?? string.Empty).Trim();

    public async Task SendAsync(string mobileNumber, string purpose, string otp, CancellationToken cancellationToken = default)
    {
        var recipient = MobileNumberHelper.ToSmsRecipient(mobileNumber);
        var masked = MobileNumberHelper.MaskMobile(recipient);

        if (!_configuration.GetValue($"{Section}:Enabled", true))
        {
            _logger.LogWarning("Chatico SMS is disabled; the {Purpose} OTP for {Mobile} was not sent by SMS.", purpose, masked);
            return;
        }
        if (new[] { "AccessToken", "Expire", "AuthSignature", "BaseUrl" }.Any(key => Setting(_configuration, key).Length == 0))
        {
            _logger.LogWarning("Chatico SMS is not configured (ChaticoSms:AccessToken, Expire, AuthSignature, BaseUrl); the {Purpose} OTP for {Mobile} was not sent by SMS.", purpose, masked);
            return;
        }
        if (recipient.Length == 0)
        {
            _logger.LogWarning("The {Purpose} OTP was not sent by SMS: the mobile number has no digits.", purpose);
            return;
        }

        try
        {
            using var response = await _client.GetAsync(BuildRequestUri(_configuration, recipient, otp), cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation("Chatico SMS accepted the {Purpose} OTP for {Mobile} (HTTP {StatusCode}).", purpose, masked, (int)response.StatusCode);
                return;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Chatico SMS rejected the {Purpose} OTP for {Mobile}: HTTP {StatusCode}, response {Body}.",
                purpose, masked, (int)response.StatusCode, Sanitize(body, otp));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // the caller's request was aborted: let it unwind as before
        }
        catch (Exception ex)
        {
            // Only the type and message: HttpRequestException / timeout messages do not include the query string.
            _logger.LogError("Chatico SMS call failed for the {Purpose} OTP to {Mobile}: {ErrorType}: {ErrorMessage}",
                purpose, masked, ex.GetType().Name, Sanitize(ex.Message, otp));
        }
    }

    /// <summary>Builds the send-sms GET URL from the ChaticoSms settings. Every query value is URL-encoded; {#num#} in the template becomes the OTP.</summary>
    public static Uri BuildRequestUri(IConfiguration configuration, string recipient, string otp)
    {
        var message = Setting(configuration, "MessageTemplate").Replace(OtpPlaceholder, otp, StringComparison.Ordinal);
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

    private string Sanitize(string? text, string otp)
    {
        var value = text ?? string.Empty;
        foreach (var secret in new[] { Setting(_configuration, "AccessToken"), Setting(_configuration, "AuthSignature"), otp })
            if (!string.IsNullOrWhiteSpace(secret))
                value = value.Replace(secret.Trim(), "***", StringComparison.Ordinal);
        return value.Length > MaxLoggedBodyLength ? value[..MaxLoggedBodyLength] + "..." : value;
    }
}
