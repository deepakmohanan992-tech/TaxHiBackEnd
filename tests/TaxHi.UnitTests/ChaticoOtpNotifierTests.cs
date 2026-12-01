using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using TaxHi.Infrastructure.Helpers;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class ChaticoOtpNotifierTests
{
    private const string Token = "TEST_ACCESS_TOKEN";
    private const string Signature = "test_auth_signature_abc";

    // Mirrors the ChaticoSms section of appsettings.json, with test credentials.
    private static IConfiguration Options(bool enabled = true, string token = Token) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ChaticoSms:Enabled"] = enabled.ToString(),
            ["ChaticoSms:BaseUrl"] = "https://chatico.in/api/sms/v1.0/send-sms",
            ["ChaticoSms:AccessToken"] = token,
            ["ChaticoSms:Expire"] = "1234567890",
            ["ChaticoSms:AuthSignature"] = Signature,
            ["ChaticoSms:Route"] = "transactional",
            ["ChaticoSms:SmsHeader"] = "AKYMPL",
            ["ChaticoSms:MessageTemplate"] = "Your TaxHi - Aykyam login OTP is {#num#} This OTP is valid for 5 minutes. Please do not share it with anyone. https://taxhibe.aykyam.net/",
            ["ChaticoSms:ContentType"] = "text",
            ["ChaticoSms:EntityId"] = "1701179560395985141",
            ["ChaticoSms:TemplateId"] = "1777179601820942130",
            ["ChaticoSms:RemoveDuplicateNumbers"] = "1",
            ["ChaticoSms:FlashSms"] = "0",
            ["ChaticoSms:HttpTimeoutSeconds"] = "15",
        }).Build();

    // ------------------------------------------------------------ number normalization
    [Theory]
    [InlineData("+919876543210", "919876543210")]
    [InlineData("  +91 98765-43210 ", "919876543210")]
    [InlineData("+1 (415) 555-0100", "14155550100")]
    [InlineData("919876543210", "919876543210")]
    [InlineData("9876543210", "9876543210")]       // nothing is prepended
    [InlineData("", "")]
    [InlineData(null, "")]
    public void ToSmsRecipient_keeps_country_code_and_strips_non_digits(string? input, string expected) =>
        Assert.Equal(expected, MobileNumberHelper.ToSmsRecipient(input));

    // ------------------------------------------------------------ URL building
    [Fact]
    public void BuildRequestUri_sets_every_parameter_and_encodes_values()
    {
        var uri = ChaticoOtpNotifier.BuildRequestUri(Options(), "919876543210", "482913");
        var query = ParseQuery(uri);

        Assert.Equal("https://chatico.in/api/sms/v1.0/send-sms", uri.GetLeftPart(UriPartial.Path));
        Assert.Equal(Token, query["accessToken"]);
        Assert.Equal("1234567890", query["expire"]);
        Assert.Equal(Signature, query["authSignature"]);
        Assert.Equal("transactional", query["route"]);
        Assert.Equal("AKYMPL", query["smsHeader"]);
        Assert.Equal("Your TaxHi - Aykyam login OTP is 482913 This OTP is valid for 5 minutes. Please do not share it with anyone. https://taxhibe.aykyam.net/", query["messageContent"]);
        Assert.Equal("919876543210", query["recipients"]);
        Assert.Equal("text", query["contentType"]);
        Assert.Equal("1701179560395985141", query["entityId"]);
        Assert.Equal("1777179601820942130", query["templateId"]);
        Assert.Equal("1", query["removeDuplicateNumbers"]);
        Assert.Equal("0", query["flashSMS"]);
        Assert.Equal(12, query.Count);

        // Spaces, ':' and '/' in the message are percent-encoded, not sent raw.
        Assert.Contains("messageContent=Your%20TaxHi%20-%20Aykyam%20login%20OTP%20is%20482913%20", uri.AbsoluteUri);
        Assert.Contains("https%3A%2F%2Ftaxhibe.aykyam.net%2F", uri.AbsoluteUri);
        Assert.DoesNotContain("{#num#}", Uri.UnescapeDataString(uri.Query));
    }

    [Fact]
    public void BuildRequestUri_encodes_reserved_characters_in_secrets()
    {
        var uri = ChaticoOtpNotifier.BuildRequestUri(Options(token: "a&b=c+d"), "1", "000000");
        Assert.Contains("accessToken=a%26b%3Dc%2Bd&", uri.AbsoluteUri);
        Assert.Equal("a&b=c+d", ParseQuery(uri)["accessToken"]);
    }

    // ------------------------------------------------------------ SendAsync
    [Fact]
    public async Task SendAsync_calls_gateway_with_normalized_recipient()
    {
        var handler = new FakeHandler();
        var logger = new ListLogger();
        var notifier = Create(handler, Options(), logger);

        await notifier.SendAsync(" +91 98765 43210 ", "Login", "123456");

        Assert.Equal(1, handler.Calls);
        Assert.Equal(HttpMethod.Get, handler.LastMethod);
        Assert.Equal("919876543210", ParseQuery(handler.LastUri!)["recipients"]);
        Assert.Contains("OTP is 123456 ", ParseQuery(handler.LastUri!)["messageContent"]);
        AssertNoSecretsLogged(logger, "123456");
    }

    [Fact]
    public async Task SendAsync_logs_gateway_error_without_secrets_or_url_and_does_not_throw()
    {
        var handler = new FakeHandler { Status = HttpStatusCode.Unauthorized, Body = $"bad token {Token} sig {Signature} otp 654321" };
        var logger = new ListLogger();

        await Create(handler, Options(), logger).SendAsync("+919876543210", "Login", "654321");

        Assert.Equal(1, handler.Calls);
        Assert.Contains(logger.Messages, m => m.Level == LogLevel.Error && m.Text.Contains("HTTP 401"));
        AssertNoSecretsLogged(logger, "654321");
    }

    [Fact]
    public async Task SendAsync_swallows_transport_failures()
    {
        var handler = new FakeHandler { Throw = new HttpRequestException("No such host is known.") };
        var logger = new ListLogger();

        await Create(handler, Options(), logger).SendAsync("+919876543210", "Login", "111111");

        Assert.Contains(logger.Messages, m => m.Level == LogLevel.Error && m.Text.Contains("HttpRequestException"));
        AssertNoSecretsLogged(logger, "111111");
    }

    [Fact]
    public async Task SendAsync_rethrows_when_the_caller_cancels()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var notifier = Create(new FakeHandler(), Options(), new ListLogger());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => notifier.SendAsync("+919876543210", "Login", "111111", cts.Token));
    }

    [Theory]
    [InlineData(false, Token)]   // disabled
    [InlineData(true, "")]       // credentials missing (placeholder appsettings)
    public async Task SendAsync_skips_gateway_when_disabled_or_unconfigured(bool enabled, string token)
    {
        var handler = new FakeHandler();
        var logger = new ListLogger();

        await Create(handler, Options(enabled, token), logger).SendAsync("+919876543210", "Login", "222222");

        Assert.Equal(0, handler.Calls);
        Assert.Contains(logger.Messages, m => m.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task SendAsync_skips_gateway_when_number_has_no_digits()
    {
        var handler = new FakeHandler();
        await Create(handler, Options(), new ListLogger()).SendAsync(" + ", "Login", "333333");
        Assert.Equal(0, handler.Calls);
    }

    // ------------------------------------------------------------ cancellation template
    private static IConfiguration WithCancellation(bool ownCredentials = true)
    {
        var values = new Dictionary<string, string?>
        {
            ["ChaticoSms:CancellationTemplateId"] = "1777179611275003184",
            ["ChaticoSms:CancellationMessageTemplate"] = "Your TaxHi - Aykyam cancellation OTP is {#otp#}. Valid for 5 minutes. Please do not share it with anyone. https://taxhibe.aykyam.net/",
        };
        if (ownCredentials)
        {
            values["ChaticoSms:CancellationExpire"] = "2111737166";
            values["ChaticoSms:CancellationAuthSignature"] = "cancel_signature_xyz";
        }
        return new ConfigurationBuilder().AddConfiguration(Options()).AddInMemoryCollection(values).Build();
    }

    [Theory]
    [InlineData("BookingCancellation:42", true)]
    [InlineData("GuestCancellation:T1126-1", true)]
    [InlineData("Login", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsCancellationPurpose_only_matches_cancellation_otps(string? purpose, bool expected) =>
        Assert.Equal(expected, ChaticoOtpNotifier.IsCancellationPurpose(purpose));

    [Fact]
    public void BuildRequestUri_for_cancellation_uses_its_template_ids_and_credentials()
    {
        var query = ParseQuery(ChaticoOtpNotifier.BuildRequestUri(WithCancellation(), "919876543210", "482913", cancellation: true));

        Assert.Equal("Your TaxHi - Aykyam cancellation OTP is 482913. Valid for 5 minutes. Please do not share it with anyone. https://taxhibe.aykyam.net/", query["messageContent"]);
        Assert.Equal("1777179611275003184", query["templateId"]);
        Assert.Equal("2111737166", query["expire"]);
        Assert.Equal("cancel_signature_xyz", query["authSignature"]);
        Assert.Equal(Token, query["accessToken"]);                       // shared: falls back to the login access token
        Assert.Equal("1701179560395985141", query["entityId"]);
        Assert.Equal("AKYMPL", query["smsHeader"]);
        Assert.Equal("919876543210", query["recipients"]);
        Assert.Equal(12, query.Count);
    }

    [Fact]
    public void BuildRequestUri_for_login_is_unaffected_by_cancellation_settings()
    {
        var query = ParseQuery(ChaticoOtpNotifier.BuildRequestUri(WithCancellation(), "919876543210", "482913"));
        Assert.Equal("1777179601820942130", query["templateId"]);
        Assert.Equal("1234567890", query["expire"]);
        Assert.StartsWith("Your TaxHi - Aykyam login OTP is 482913 ", query["messageContent"]);
    }

    [Theory]
    [InlineData("BookingCancellation:7", "1777179611275003184")]
    [InlineData("GuestCancellation:T1-1", "1777179611275003184")]
    [InlineData("Login", "1777179601820942130")]
    public async Task SendAsync_picks_the_template_by_purpose(string purpose, string expectedTemplateId)
    {
        var handler = new FakeHandler();
        await Create(handler, WithCancellation(), new ListLogger()).SendAsync("+919876543210", purpose, "123456");
        Assert.Equal(expectedTemplateId, ParseQuery(handler.LastUri!)["templateId"]);
    }

    [Fact]
    public async Task SendAsync_skips_cancellation_sms_without_a_cancellation_template()
    {
        var handler = new FakeHandler();
        var logger = new ListLogger();
        await Create(handler, Options(), logger).SendAsync("+919876543210", "BookingCancellation:7", "123456");
        Assert.Equal(0, handler.Calls);   // the login template is never used for a cancellation OTP
        Assert.Contains(logger.Messages, m => m.Level == LogLevel.Warning);
    }

    // ------------------------------------------------------------ helpers
    private static ChaticoOtpNotifier Create(FakeHandler handler, IConfiguration options, ListLogger logger) =>
        new(new HttpClient(handler), options, logger);

    private static void AssertNoSecretsLogged(ListLogger logger, string otp)
    {
        foreach (var (_, text) in logger.Messages)
        {
            Assert.DoesNotContain(Token, text);
            Assert.DoesNotContain(Signature, text);
            Assert.DoesNotContain(otp, text);
            Assert.DoesNotContain("chatico.in", text);
            Assert.DoesNotContain("9876543210", text);   // the number is masked
        }
    }

    private static Dictionary<string, string> ParseQuery(Uri uri) =>
        uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : ""));

    private sealed class FakeHandler : HttpMessageHandler
    {
        public int Calls; public Uri? LastUri; public HttpMethod? LastMethod;
        public HttpStatusCode Status = HttpStatusCode.OK; public string Body = "{\"status\":\"success\"}"; public Exception? Throw;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++; LastUri = request.RequestUri; LastMethod = request.Method;
            if (Throw is not null) throw Throw;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
        }
    }

    private sealed class ListLogger : ILogger<ChaticoOtpNotifier>
    {
        public List<(LogLevel Level, string Text)> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add((logLevel, formatter(state, exception) + (exception is null ? "" : " " + exception)));
    }
}
