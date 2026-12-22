using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TaxHi.Application.Models.Booking;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class BookingCancellationSmsServiceTests
{
    private const string Template =
        "Dear {#GuestName}, booking {#BookingID} on {#TravelDate} is cancelled.\n\nRefund in {#workingdays} working days. Contact {#SupportMobile}.";

    private static IConfiguration Config(params (string Key, string? Value)[] overrides)
    {
        var values = new Dictionary<string, string?>
        {
            ["ChaticoSms:BaseUrl"] = "https://chatico.test/send-sms",
            ["ChaticoSms:AccessToken"] = "TOKEN",
            ["ChaticoSms:Expire"] = "2111737725",
            ["ChaticoSms:AuthSignature"] = "SIGNATURE",
            ["ChaticoSms:TemplateId"] = "LOGIN-ID",
            ["ChaticoSms:MessageTemplate"] = "login {#num#}",
            ["ChaticoSms:BookingCancellationTemplateId"] = "CANCEL-ID",
            ["ChaticoSms:BookingCancellationMessageTemplate"] = Template,
            ["ChaticoSms:BookingCancellationRefundWorkingDays"] = "5-7",
        };
        foreach (var (key, value) in overrides) values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static BookingConfirmationEmailDto Booking() => new()
    {
        BookingNo = "TH1126-13334779",
        CustomerName = "Test\r\n\t  Customer",
        CustomerPhone = "9876543210",
        ContactPersonMobile = "+91 98470-12345",
        PickupDateTime = new DateTime(2026, 12, 20, 7, 5, 0),
    };

    [Fact]
    public void BuildMessage_replaces_every_token_and_keeps_the_template_line_breaks() =>
        Assert.Equal(
            "Dear Test Customer, booking TH1126-13334779 on 20 Dec 2026 is cancelled.\n\nRefund in 5-7 working days. Contact 919847012345.",
            BookingCancellationSmsService.BuildMessage(Config(), Booking()));

    [Fact]
    public void BuildMessage_defaults_missing_values() =>
        Assert.Equal(
            "Dear Customer, booking Not available on Not available is cancelled.\n\nRefund in 5-7 working days. Contact our support team.",
            BookingCancellationSmsService.BuildMessage(Config(), new BookingConfirmationEmailDto { CustomerName = "  " }));

    [Fact]
    public void Configured_support_number_wins_and_token_like_names_are_not_expanded()
    {
        var booking = Booking();
        booking.CustomerName = "{#BookingID}";

        var message = BookingCancellationSmsService.BuildMessage(Config(("ChaticoSms:BookingCancellationSupportMobile", "1800123456")), booking);

        Assert.StartsWith("Dear {#BookingID}, booking TH1126-13334779", message);
        Assert.EndsWith("Contact 1800123456.", message);
    }

    [Fact]
    public async Task Send_uses_the_cancellation_template_id_and_shared_credentials()
    {
        var handler = new Handler();

        Assert.True(await Create(handler, Config()).SendBookingCancelledAsync(Booking()));

        var query = Assert.Single(handler.Requests).Query;
        Assert.Contains("templateId=CANCEL-ID", query);
        Assert.Contains("accessToken=TOKEN", query);
        Assert.Contains("recipients=9876543210", query);
    }

    [Theory]
    [InlineData("ChaticoSms:BookingCancellationTemplateId", "")]        // never falls back to the login template
    [InlineData("ChaticoSms:BookingCancellationMessageTemplate", "")]
    [InlineData("ChaticoSms:BookingCancellationRefundWorkingDays", "")]
    [InlineData("ChaticoSms:Enabled", "false")]
    public async Task Send_does_nothing_when_off_or_unconfigured(string key, string value)
    {
        var handler = new Handler();
        Assert.False(await Create(handler, Config((key, value))).SendBookingCancelledAsync(Booking()));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Send_returns_false_without_throwing_on_gateway_errors() =>
        Assert.False(await Create(new Handler { Status = HttpStatusCode.BadRequest }, Config()).SendBookingCancelledAsync(Booking()));

    private static BookingCancellationSmsService Create(Handler handler, IConfiguration configuration) =>
        new(new HttpClient(handler), configuration, NullLogger<BookingCancellationSmsService>.Instance);

    private sealed class Handler : HttpMessageHandler
    {
        public List<Uri> Requests = [];
        public HttpStatusCode Status = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent("{}") });
        }
    }
}
