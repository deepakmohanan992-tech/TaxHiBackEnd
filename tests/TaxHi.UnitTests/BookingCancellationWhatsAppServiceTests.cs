using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class BookingCancellationWhatsAppServiceTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] overrides)
    {
        var values = new Dictionary<string, string?>
        {
            ["ChaticoWhatsApp:Url"] = "https://chatico.test/send-campaign",
            ["ChaticoWhatsApp:AccessToken"] = "TOKEN",
            ["ChaticoWhatsApp:Expire"] = "2111737725",
            ["ChaticoWhatsApp:AuthSignature"] = "SIGNATURE",
            ["ChaticoWhatsApp:TemplateName"] = "trip_booking",
            ["ChaticoCancellationWhatsApp:TemplateName"] = "trip_cancelled",
            ["ChaticoWhatsApp:BookingIdPrefix"] = "#",
            ["ChaticoCancellationWhatsApp:RefundWorkingDays"] = "5-7",
            ["ChaticoCancellationWhatsApp:BodyVariableOrder:0"] = "customer_name",
            ["ChaticoCancellationWhatsApp:BodyVariableOrder:1"] = "booking_id",
            ["ChaticoCancellationWhatsApp:BodyVariableOrder:2"] = "travel_date",
            ["ChaticoCancellationWhatsApp:BodyVariableOrder:3"] = "pickup_location",
            ["ChaticoCancellationWhatsApp:BodyVariableOrder:4"] = "drop_location",
            ["ChaticoCancellationWhatsApp:BodyVariableOrder:5"] = "support_contact",
            ["ChaticoCancellationWhatsApp:BodyVariableOrder:6"] = "refund_days",
        };
        foreach (var (key, value) in overrides) values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static BookingConfirmationEmailDto Booking() => new()
    {
        BookingId = 5,
        BookingNo = "TH1126-13334779",
        CustomerName = "Test Customer",
        CustomerPhone = "9876543210",
        ContactPersonMobile = "+91 98470-12345",
        ContactPersonEmail = "ops@aykyam.test",
        TripType = "One way",
        PickupDateTime = new DateTime(2026, 12, 20, 7, 5, 0),
        PickupLocation = "Kochi,\r\n\tKerala,     India",
        DropLocation = "Bengaluru, Karnataka, India",
    };

    private static string?[] Variables(IConfiguration configuration, BookingConfirmationEmailDto booking) =>
        BookingCancellationWhatsAppService.BuildPayload(configuration, booking, "919876543210")
            ["components"]!["body"]!["variables"]!.AsArray().Select(v => (string?)v).ToArray();

    [Fact]
    public void BuildPayload_maps_the_seven_template_variables_in_order()
    {
        var payload = BookingCancellationWhatsAppService.BuildPayload(Config(), Booking(), "919876543210");

        Assert.Equal("trip_cancelled", (string?)payload["templateName"]);   // not the confirmation template
        Assert.Equal("TOKEN", (string?)payload["accessToken"]);             // shared gateway credentials
        Assert.Equal(
            ["Test Customer", "#TH1126-13334779", "20 Dec 2026", "Kochi, Kerala, India",
             "Bengaluru, Karnataka, India", "919847012345", "5-7"],
            Variables(Config(), Booking()));
    }

    [Fact]
    public void Missing_values_are_defaulted_so_no_variable_is_empty()
    {
        var booking = new BookingConfirmationEmailDto { CustomerName = " \n ", PickupLocation = "", ContactPersonMobile = "12" };

        Assert.Equal(
            ["Customer", "Not available", "Not available", "Not available", "Not applicable", "our support team", "5-7"],
            Variables(Config(), booking));
    }

    [Fact]
    public void Cities_stand_in_for_missing_locations_and_long_addresses_are_cut()
    {
        var booking = Booking();
        booking.PickupLocation = null;
        booking.PickupCity = "Kochi";
        booking.DropLocation = new string('a', 400);

        var variables = Variables(Config(), booking);

        Assert.Equal("Kochi", variables[3]);
        Assert.Equal(150, variables[4]!.Length);
        Assert.EndsWith("...", variables[4]);
    }

    [Fact]
    public void Support_contact_and_refund_window_can_be_configured()
    {
        var variables = Variables(Config(
            ("ChaticoCancellationWhatsApp:SupportContact", "help@taxhi.test"),
            ("ChaticoCancellationWhatsApp:RefundWorkingDays", "7")), Booking());

        Assert.Equal("help@taxhi.test", variables[5]);
        Assert.Equal("7", variables[6]);
    }

    [Fact]
    public void Support_contact_falls_back_to_the_vendor_email_then_the_helpline()
    {
        var booking = Booking();
        booking.ContactPersonMobile = null;
        Assert.Equal("ops@aykyam.test", Variables(Config(), booking)[5]);

        booking.ContactPersonEmail = null;
        Assert.Equal("1800 000 000", Variables(Config(("BookingEmail:HelplinePhone", "1800 000 000")), booking)[5]);
    }

    [Fact]
    public void Unknown_variable_name_is_rejected() =>
        Assert.Throws<InvalidOperationException>(() =>
            Variables(Config(("ChaticoCancellationWhatsApp:BodyVariableOrder:0", "typo")), Booking()));

    [Fact]
    public async Task Send_posts_once()
    {
        var handler = new Handler();
        Assert.True(await Create(handler, Config()).SendBookingCancelledAsync(Booking()));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("ChaticoCancellationWhatsApp:TemplateName", "")]   // never falls back to the confirmation template
    [InlineData("ChaticoCancellationWhatsApp:Enabled", "false")]
    [InlineData("ChaticoWhatsApp:AccessToken", "")]
    [InlineData("ChaticoCancellationWhatsApp:RefundWorkingDays", " ")]
    public async Task Send_does_nothing_when_off_or_unconfigured(string key, string value)
    {
        var handler = new Handler();
        Assert.False(await Create(handler, Config((key, value))).SendBookingCancelledAsync(Booking()));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Send_returns_false_without_throwing_on_gateway_errors_or_a_missing_number()
    {
        Assert.False(await Create(new Handler { Status = HttpStatusCode.BadRequest }, Config()).SendBookingCancelledAsync(Booking()));

        var booking = Booking();
        booking.CustomerPhone = null;
        var handler = new Handler();
        Assert.False(await Create(handler, Config()).SendBookingCancelledAsync(booking));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("customer@example.test")]
    [InlineData(null)]                     // the email step fails; the WhatsApp message must still go
    public async Task Cancellation_notification_sends_the_whatsapp_message_even_when_the_email_cannot_go(string? email)
    {
        var booking = Booking();
        booking.CustomerEmail = email;
        var whatsApp = new FakeWhatsApp();
        var service = new BookingConfirmationEmailService(new FakeEmailRepo(booking), null!, null!, null!, null!,
            new ConfigurationBuilder().Build(), NullLogger<BookingConfirmationEmailService>.Instance, whatsApp);

        await service.SendBookingCancellationAsync(5, 1, new BookingCancellationEmailInfo("r", null, DateTime.Now, 0m, "NotApplicable"));

        Assert.Same(booking, Assert.Single(whatsApp.Sent));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)] // an email-only account gets no WhatsApp message
    public async Task Cancellation_whatsapp_is_not_sent_to_email_only_users(bool emailOnly, int expected)
    {
        var whatsApp = new FakeWhatsApp();
        var service = new BookingConfirmationEmailService(new FakeEmailRepo(Booking()), null!, null!, null!, null!,
            new ConfigurationBuilder().Build(), NullLogger<BookingConfirmationEmailService>.Instance, whatsApp,
            emailUsers: new BookingCancellationTests.FakeEmailUsers(emailOnly));

        await service.SendBookingCancellationAsync(5, 1, new BookingCancellationEmailInfo("r", null, DateTime.Now, 0m, "NotApplicable"));

        Assert.Equal(expected, whatsApp.Sent.Count);
    }

    private static BookingCancellationWhatsAppService Create(Handler handler, IConfiguration configuration) =>
        new(new HttpClient(handler), configuration, NullLogger<BookingCancellationWhatsAppService>.Instance);

    private sealed class Handler : HttpMessageHandler
    {
        public int Calls;
        public HttpStatusCode Status = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent("{}") });
        }
    }

    private sealed class FakeWhatsApp : IBookingCancellationWhatsAppService
    {
        public List<BookingConfirmationEmailDto> Sent = [];

        public Task<bool> SendBookingCancelledAsync(BookingConfirmationEmailDto booking, CancellationToken cancellationToken = default)
        {
            Sent.Add(booking);
            return Task.FromResult(true);
        }
    }

    private sealed class FakeEmailRepo(BookingConfirmationEmailDto details) : IBookingEmailRepository
    {
        public Task<BookingConfirmationEmailDto?> GetConfirmationEmailDetailsAsync(long bookingId, long userId, CancellationToken cancellationToken = default) =>
            Task.FromResult<BookingConfirmationEmailDto?>(details);
    }
}
