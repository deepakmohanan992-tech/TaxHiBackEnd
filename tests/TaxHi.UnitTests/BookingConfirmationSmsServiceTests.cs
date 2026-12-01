using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TaxHi.Application.Models.Booking;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class BookingConfirmationSmsServiceTests
{
    private const string Token = "TEST_ACCESS_TOKEN";
    private const string Signature = "login_signature_abc";
    private const string Template =
        "Hi {#content#},\n\nYour {#trip_type#} booking #{#booking_id#} @ {#pickup_time#}, {#pickup_date#}, {#pickup_location#} is confirmed.\n\n" +
        "You will receive your driver details within {#hour#} hour(s) before your scheduled pickup time.\n\nThank you,\nTeam TaxHi - Aykyam";

    private static IConfiguration Config(bool withTemplate = true, bool enabled = true, string? hours = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["ChaticoSms:Enabled"] = enabled.ToString(),
            ["ChaticoSms:BaseUrl"] = "https://chatico.in/api/sms/v1.0/send-sms",
            ["ChaticoSms:AccessToken"] = Token,
            ["ChaticoSms:Expire"] = "1234567890",
            ["ChaticoSms:AuthSignature"] = Signature,
            ["ChaticoSms:Route"] = "transactional",
            ["ChaticoSms:SmsHeader"] = "AKYMPL",
            ["ChaticoSms:ContentType"] = "text",
            ["ChaticoSms:EntityId"] = "1701179560395985141",
            ["ChaticoSms:TemplateId"] = "1777179601820942130",            // login template: must never be used here
            ["ChaticoSms:MessageTemplate"] = "login {#num#}",
            ["ChaticoSms:RemoveDuplicateNumbers"] = "1",
            ["ChaticoSms:FlashSms"] = "0",
            ["ChaticoSms:BookingConfirmationExpire"] = "2111737166",
            ["ChaticoSms:BookingConfirmationAuthSignature"] = "booking_signature_xyz",
            ["ChaticoSms:BookingConfirmationDriverDetailsHours"] = hours,
        };
        if (withTemplate)
        {
            values["ChaticoSms:BookingConfirmationTemplateId"] = "1777179610225370607";
            values["ChaticoSms:BookingConfirmationMessageTemplate"] = Template;
        }
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static BookingConfirmationEmailDto Booking() => new()
    {
        BookingId = 5,
        BookingNo = "TH1126-13334779",
        CustomerName = "Deepak Mohanan",
        CustomerPhone = "+91 98765-43210",
        TripType = "One Way Drop",
        PickupDateTime = new DateTime(2026, 11, 15, 7, 0, 0),
        PickupLocation = "Kochi, Kochi, Kerala, India",
    };

    [Fact]
    public void BuildMessage_fills_every_placeholder()
    {
        var message = BookingConfirmationSmsService.BuildMessage(Config(), Booking());

        Assert.Equal(
            "Hi Deepak Mohanan,\n\nYour One Way Drop booking #TH1126-13334779 @ 7:00 AM, 15 Nov 2026, Kochi, Kochi, Kerala, India is confirmed.\n\n" +
            "You will receive your driver details within 1 hour(s) before your scheduled pickup time.\n\nThank you,\nTeam TaxHi - Aykyam", message);
        Assert.DoesNotContain("{#", message);
    }

    [Fact]
    public void BuildMessage_uses_configured_hours_and_pm_times()
    {
        var booking = Booking();
        booking.PickupDateTime = new DateTime(2026, 1, 5, 18, 30, 0);
        var message = BookingConfirmationSmsService.BuildMessage(Config(hours: "2"), booking);
        Assert.Contains("@ 6:30 PM, 5 Jan 2026,", message);
        Assert.Contains("within 2 hour(s)", message);
    }

    [Fact]
    public void BuildRequestUri_uses_the_booking_template_and_encodes_newlines()
    {
        var uri = BookingConfirmationSmsService.BuildRequestUri(Config(), "919876543210", BookingConfirmationSmsService.BuildMessage(Config(), Booking()));
        var query = ParseQuery(uri);

        Assert.Equal("1777179610225370607", query["templateId"]);
        Assert.Equal("2111737166", query["expire"]);
        Assert.Equal("booking_signature_xyz", query["authSignature"]);
        Assert.Equal(Token, query["accessToken"]);                   // falls back to the login access token
        Assert.Equal("919876543210", query["recipients"]);
        Assert.Equal("AKYMPL", query["smsHeader"]);
        Assert.Equal(12, query.Count);
        Assert.Contains("%0A%0A", uri.AbsoluteUri);                  // newlines are percent-encoded
        Assert.DoesNotContain("\n", uri.AbsoluteUri);
        Assert.Contains("Hi Deepak Mohanan,\n\nYour One Way Drop", query["messageContent"]);
    }

    [Fact]
    public async Task SendBookingConfirmedAsync_sends_one_get_to_the_normalized_number()
    {
        var handler = new FakeHandler();
        var logger = new ListLogger();

        var sent = await Create(handler, Config(), logger).SendBookingConfirmedAsync(Booking());

        Assert.True(sent);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(HttpMethod.Get, handler.LastMethod);
        Assert.Equal("919876543210", ParseQuery(handler.LastUri!)["recipients"]);
        AssertNoSecretsLogged(logger);
        Assert.Contains(logger.Messages, m => m.Level == LogLevel.Information && m.Text.Contains("response {\"status\":\"success\"}"));
    }

    [Fact]
    public async Task SendBookingConfirmedAsync_logs_gateway_errors_without_secrets_and_returns_false()
    {
        var handler = new FakeHandler { Status = HttpStatusCode.Unauthorized, Body = $"bad {Token} booking_signature_xyz" };
        var logger = new ListLogger();

        var sent = await Create(handler, Config(), logger).SendBookingConfirmedAsync(Booking());

        Assert.False(sent);
        Assert.Contains(logger.Messages, m => m.Level == LogLevel.Error && m.Text.Contains("HTTP 401"));
        AssertNoSecretsLogged(logger);
    }

    [Fact]
    public async Task SendBookingConfirmedAsync_swallows_transport_failures()
    {
        var handler = new FakeHandler { Throw = new HttpRequestException("No such host is known.") };
        var logger = new ListLogger();

        Assert.False(await Create(handler, Config(), logger).SendBookingConfirmedAsync(Booking()));
        Assert.Contains(logger.Messages, m => m.Level == LogLevel.Error && m.Text.Contains("HttpRequestException"));
        AssertNoSecretsLogged(logger);
    }

    [Fact]
    public async Task SendBookingConfirmedAsync_skips_without_a_booking_template_or_when_disabled()
    {
        var handler = new FakeHandler();
        Assert.False(await Create(handler, Config(withTemplate: false), new ListLogger()).SendBookingConfirmedAsync(Booking()));  // login template is never reused
        Assert.False(await Create(handler, Config(enabled: false), new ListLogger()).SendBookingConfirmedAsync(Booking()));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(null, true)]       // no phone
    [InlineData(" + ", true)]      // no digits
    [InlineData("+919876543210", false)]  // no pickup time
    public async Task SendBookingConfirmedAsync_skips_when_data_is_missing(string? phone, bool phoneProblem)
    {
        var booking = Booking();
        booking.CustomerPhone = phone;
        if (!phoneProblem) booking.PickupDateTime = null;
        var handler = new FakeHandler();

        Assert.False(await Create(handler, Config(), new ListLogger()).SendBookingConfirmedAsync(booking));
        Assert.Equal(0, handler.Calls);
    }

    // ------------------------------------------------------------ helpers
    private static BookingConfirmationSmsService Create(FakeHandler handler, IConfiguration configuration, ListLogger logger) =>
        new(new HttpClient(handler), configuration, logger);

    private static void AssertNoSecretsLogged(ListLogger logger)
    {
        foreach (var (_, text) in logger.Messages)
        {
            Assert.DoesNotContain(Token, text);
            Assert.DoesNotContain(Signature, text);
            Assert.DoesNotContain("booking_signature_xyz", text);
            Assert.DoesNotContain("chatico.in", text);
            Assert.DoesNotContain("9876543210", text);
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
            Calls++; LastUri = request.RequestUri; LastMethod = request.Method;
            if (Throw is not null) throw Throw;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
        }
    }

    private sealed class ListLogger : ILogger<BookingConfirmationSmsService>
    {
        public List<(LogLevel Level, string Text)> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add((logLevel, formatter(state, exception) + (exception is null ? "" : " " + exception)));
    }
}
