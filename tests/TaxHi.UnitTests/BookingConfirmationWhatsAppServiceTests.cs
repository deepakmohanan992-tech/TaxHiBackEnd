using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TaxHi.Application.Models.Booking;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class BookingConfirmationWhatsAppServiceTests
{
    private const string Token = "WA_TEST_TOKEN";
    private const string Signature = "wa_test_signature";

    private static IConfiguration Config(bool enabled = true, string token = Token, string[]? order = null, string? hours = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["ChaticoWhatsApp:Enabled"] = enabled.ToString(),
            ["ChaticoWhatsApp:Url"] = "https://chatico.test/api/whatsapp/123/v1.0/send-campaign",
            ["ChaticoWhatsApp:AccessToken"] = token,
            ["ChaticoWhatsApp:Expire"] = "2111737725",
            ["ChaticoWhatsApp:AuthSignature"] = Signature,
            ["ChaticoWhatsApp:CampaignName"] = "camp",
            ["ChaticoWhatsApp:TemplateName"] = "trip_booking",
            ["ChaticoWhatsApp:ScheduleTime"] = "0",
            ["ChaticoWhatsApp:WebHookId"] = "null",
            ["ChaticoWhatsApp:CountryCode"] = "",
            ["ChaticoWhatsApp:DriverDetailsHours"] = hours,
        };
        for (var i = 0; order is not null && i < order.Length; i++)
            values[$"ChaticoWhatsApp:BodyVariableOrder:{i}"] = order[i];
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static BookingConfirmationEmailDto Booking() => new()
    {
        BookingId = 5,
        BookingNo = "TH1126-13334779",
        CustomerName = "Deepak Mohanan",
        CustomerPhone = "+91 98765-43210",
        VendorName = "Aykyam",
        TripType = "One Way Drop",
        PickupDateTime = new DateTime(2026, 11, 15, 7, 0, 0),
        PickupLocation = "Kochi, Kochi, Kerala, India",
        PickupCity = "Kochi",
    };

    [Fact]
    public void BuildPayload_matches_the_campaign_contract_and_default_variable_order()
    {
        var payload = BookingConfirmationWhatsAppService.BuildPayload(Config(), Booking(), "919876543210");

        Assert.Equal(Token, (string?)payload["accessToken"]);
        Assert.Equal(2111737725L, (long?)payload["expire"]);                    // a JSON number, as the gateway expects
        Assert.Equal(Signature, (string?)payload["authSignature"]);
        Assert.Equal("camp", (string?)payload["campaignName"]);
        Assert.Equal("trip_booking", (string?)payload["templateName"]);
        Assert.Equal("919876543210", (string?)payload["recipient"]);              // country code already included
        Assert.Equal("0", (string?)payload["scheduleTime"]);
        Assert.Equal("null", (string?)payload["webHookId"]);
        Assert.Equal("", (string?)payload["countryCode"]);

        var variables = payload["components"]!["body"]!["variables"]!.AsArray().Select(v => (string?)v).ToArray();
        Assert.Equal(["Deepak Mohanan", "Aykyam", "One Way Drop", "#TH1126-13334779", "7:00 AM", "15 Nov 2026, from Kochi, Kochi, Kerala, India", "1"], variables);
    }

    [Fact]
    public void BuildPayload_honours_a_configured_variable_order_and_hours()
    {
        var order = new[] { "customer_name", "vendor_name", "booking_id", "hour", "pickup_date", "pickup_time", "trip_type", "pickup_location" };
        var booking = Booking();
        booking.PickupDateTime = new DateTime(2026, 1, 5, 18, 30, 0);
        var payload = BookingConfirmationWhatsAppService.BuildPayload(Config(order: order, hours: "2"), booking, "919876543210");

        var variables = payload["components"]!["body"]!["variables"]!.AsArray().Select(v => (string?)v).ToArray();
        Assert.Equal(["Deepak Mohanan", "Aykyam", "#TH1126-13334779", "2", "5 Jan 2026", "6:30 PM", "One Way Drop", "Kochi, Kochi, Kerala, India"], variables);
    }

    [Fact]
    public void BuildPayload_uses_TaxHi_when_vendor_name_is_missing()
    {
        var booking = Booking();
        booking.VendorName = " ";

        var payload = BookingConfirmationWhatsAppService.BuildPayload(Config(), booking, "919876543210");

        var variables = payload["components"]!["body"]!["variables"]!.AsArray().Select(v => (string?)v).ToArray();
        Assert.Equal("TaxHi", variables[1]);
    }

    [Fact]
    public void BuildPayload_appends_the_vendor_phone_to_the_vendor_name()
    {
        var booking = Booking();
        booking.VendorName = "Southern Star Cabs";
        booking.ContactPersonMobile = "+91 94470-12345";

        var payload = BookingConfirmationWhatsAppService.BuildPayload(Config(), booking, "919876543210");

        var variables = payload["components"]!["body"]!["variables"]!.AsArray().Select(v => (string?)v).ToArray();
        Assert.Equal(7, variables.Length);
        Assert.Equal("Southern Star Cabs(ph - 919447012345)", variables[1]);
        Assert.Equal("Deepak Mohanan", variables[0]);
        Assert.Equal("One Way Drop", variables[2]);
    }

    [Theory]
    [InlineData(null, "Southern Star Cabs")]
    [InlineData("", "Southern Star Cabs")]
    [InlineData("  ", "Southern Star Cabs")]
    [InlineData("12345", "Southern Star Cabs")]                                    // not a usable number
    [InlineData("9447012345", "Southern Star Cabs(ph - 9447012345)")]
    [InlineData("abc, 9447012345 / 9447099999", "Southern Star Cabs(ph - 9447012345)")] // first usable number
    public void VendorNameWithPhone_falls_back_to_the_name_alone(string? mobile, string expected)
    {
        var booking = Booking();
        booking.VendorName = " Southern Star Cabs ";
        booking.ContactPersonMobile = mobile;
        Assert.Equal(expected, BookingConfirmationWhatsAppService.VendorNameWithPhone(booking));
    }

    [Fact]
    public void BuildPayload_rejects_an_unknown_variable_name()
    {
        var config = Config(order: ["customer_name", "nope"]);
        Assert.Throws<InvalidOperationException>(() => BookingConfirmationWhatsAppService.BuildPayload(config, Booking(), "1"));
    }

    [Fact]
    public async Task SendBookingConfirmedAsync_posts_json_to_the_configured_url()
    {
        var handler = new FakeHandler();
        var logger = new ListLogger();

        var sent = await Create(handler, Config(), logger).SendBookingConfirmedAsync(Booking());

        Assert.True(sent);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(HttpMethod.Post, handler.LastMethod);
        Assert.Equal("https://chatico.test/api/whatsapp/123/v1.0/send-campaign", handler.LastUri!.ToString());
        Assert.Equal("application/json", handler.LastContentType);
        var sentBody = JsonNode.Parse(handler.LastBody)!;
        Assert.Equal("919876543210", (string?)sentBody["recipient"]);
        Assert.Equal(7, sentBody["components"]!["body"]!["variables"]!.AsArray().Count);
        AssertNoSecretsLogged(logger);
    }

    [Fact]
    public async Task SendBookingConfirmedAsync_accepts_the_gateway_template_variable_contract()
    {
        var handler = new FakeHandler { RequiredBodyVariableCount = 7 };
        var logger = new ListLogger();

        var sent = await Create(handler, Config(), logger).SendBookingConfirmedAsync(Booking());

        Assert.True(sent);
        Assert.Equal(7, JsonNode.Parse(handler.LastBody)!["components"]!["body"]!["variables"]!.AsArray().Count);
        AssertNoSecretsLogged(logger);
    }

    [Fact]
    public async Task SendBookingConfirmedAsync_logs_gateway_errors_without_secrets_and_returns_false()
    {
        var handler = new FakeHandler { Status = HttpStatusCode.Unauthorized, Body = $"bad {Token} {Signature}" };
        var logger = new ListLogger();

        Assert.False(await Create(handler, Config(), logger).SendBookingConfirmedAsync(Booking()));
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
    public async Task SendBookingConfirmedAsync_does_not_throw_on_a_bad_variable_order()
    {
        var handler = new FakeHandler();
        Assert.False(await Create(handler, Config(order: ["bogus"]), new ListLogger()).SendBookingConfirmedAsync(Booking()));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(false, Token)]   // disabled
    [InlineData(true, "")]       // credentials missing (placeholder appsettings)
    public async Task SendBookingConfirmedAsync_skips_when_disabled_or_unconfigured(bool enabled, string token)
    {
        var handler = new FakeHandler();
        Assert.False(await Create(handler, Config(enabled, token), new ListLogger()).SendBookingConfirmedAsync(Booking()));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(" + ", true)]
    [InlineData("+919876543210", false)]   // no pickup time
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
    private static BookingConfirmationWhatsAppService Create(FakeHandler handler, IConfiguration configuration, ListLogger logger) =>
        new(new HttpClient(handler), configuration, logger);

    private static void AssertNoSecretsLogged(ListLogger logger)
    {
        foreach (var (_, text) in logger.Messages)
        {
            Assert.DoesNotContain(Token, text);
            Assert.DoesNotContain(Signature, text);
            Assert.DoesNotContain("chatico.test", text);
            Assert.DoesNotContain("9876543210", text);
        }
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public int Calls; public Uri? LastUri; public HttpMethod? LastMethod; public string LastBody = "", LastContentType = "";
        public HttpStatusCode Status = HttpStatusCode.OK; public string Body = "{\"status\":\"success\"}"; public Exception? Throw;
        public int? RequiredBodyVariableCount;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++; LastUri = request.RequestUri; LastMethod = request.Method;
            LastContentType = request.Content?.Headers.ContentType?.MediaType ?? "";
            LastBody = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            if (Throw is not null) throw Throw;
            if (RequiredBodyVariableCount is int requiredCount)
            {
                var variables = JsonNode.Parse(LastBody)!["components"]!["body"]!["variables"]!.AsArray();
                if (variables.Count != requiredCount)
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("{\"status\":\"failed\",\"message\":\"Extra key(s): body.variables7\"}")
                    };
            }
            return new HttpResponseMessage(Status) { Content = new StringContent(Body) };
        }
    }

    private sealed class ListLogger : ILogger<BookingConfirmationWhatsAppService>
    {
        public List<(LogLevel Level, string Text)> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add((logLevel, formatter(state, exception) + (exception is null ? "" : " " + exception)));
    }
}
