using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TaxHi.Application.Models.Booking;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class VendorBookingWhatsAppServiceTests
{
    private static IConfiguration Config(string template = "vendor_new_booking", bool enabled = true) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            // Gateway credentials come from the customer section, as in appsettings.json.
            ["ChaticoWhatsApp:Url"] = "https://chatico.test/send-campaign",
            ["ChaticoWhatsApp:AccessToken"] = "TOKEN",
            ["ChaticoWhatsApp:Expire"] = "2111737725",
            ["ChaticoWhatsApp:AuthSignature"] = "SIGNATURE",
            ["ChaticoWhatsApp:CampaignName"] = "camp",
            ["ChaticoWhatsApp:TemplateName"] = "trip_booking",
            ["ChaticoVendorWhatsApp:Enabled"] = enabled.ToString(),
            ["ChaticoVendorWhatsApp:TemplateName"] = template,
        }).Build();

    private static BookingConfirmationEmailDto Booking() => new()
    {
        BookingId = 5,
        BookingNo = "TH1126-13334779",
        VendorId = 3,
        VendorName = "Aykyam",
        ContactPersonEmail = "ops@aykyam.test",
        ContactPersonMobile = "+91 98470-12345",
        CustomerName = "Deepak Mohanan",
        CustomerPhone = "9876543210",
        TripType = "One way",
        PickupDateTime = new DateTime(2026, 12, 20, 7, 5, 0),
        PickupLocation = "Kochi,\nKerala, India",
        DropLocation = "Bengaluru, Karnataka, India",
        CarType = "Volvo 41 Seat",
    };

    [Fact]
    public void BuildPayload_maps_the_ten_template_variables_in_order()
    {
        var payload = VendorBookingWhatsAppService.BuildPayload(Config(), Booking(), "919847012345");

        Assert.Equal("vendor_new_booking", (string?)payload["templateName"]);   // the vendor template, not trip_booking
        Assert.Equal("TOKEN", (string?)payload["accessToken"]);                 // shared gateway credentials
        Assert.Equal("919847012345", (string?)payload["recipient"]);
        var variables = payload["components"]!["body"]!["variables"]!.AsArray().Select(v => (string?)v).ToArray();
        Assert.Equal(
            ["Aykyam", "TH1126-13334779", "One way", "20 Dec 2026", "7:05 AM", "Kochi, Kerala, India",
             "Bengaluru, Karnataka, India", "Deepak Mohanan", "9876543210", "Volvo 41 Seat"],
            variables);
    }

    [Fact]
    public void BuildPayload_never_leaves_a_variable_empty()
    {
        var booking = new BookingConfirmationEmailDto { BookingNo = "B1", PickupDateTime = new DateTime(2026, 12, 20, 7, 0, 0) };
        var variables = VendorBookingWhatsAppService.BuildPayload(Config(), booking, "919847012345")["components"]!["body"]!["variables"]!.AsArray();

        Assert.Equal(10, variables.Count);
        Assert.All(variables, v => Assert.False(string.IsNullOrWhiteSpace((string?)v)));
        Assert.Equal("Not applicable", (string?)variables[6]);   // no drop on e.g. a local trip
    }

    [Theory]
    [InlineData("+91 98470-12345", "919847012345")]
    [InlineData("98470 12345 / 98950 54321", "9847012345")]
    [InlineData("98470 12345", "9847012345")]
    [InlineData("", "")]
    [InlineData("12345", "")]                    // too short to be a mobile number
    [InlineData(null, "")]
    public void VendorRecipient_takes_the_first_number_and_ignores_emails(string? contact, string expected) =>
        Assert.Equal(expected, VendorBookingWhatsAppService.VendorRecipient(new BookingConfirmationEmailDto { ContactPersonMobile = contact, ContactPersonEmail = "ops@aykyam.test" }));

    [Fact]
    public async Task Send_posts_once_and_returns_true()
    {
        var handler = new Handler();
        Assert.True(await Create(handler, Config()).SendBookingConfirmedAsync(Booking()));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Send_returns_false_without_throwing_on_gateway_errors()
    {
        Assert.False(await Create(new Handler { Status = HttpStatusCode.Unauthorized }, Config()).SendBookingConfirmedAsync(Booking()));
        Assert.False(await Create(new Handler { Throw = new HttpRequestException("down") }, Config()).SendBookingConfirmedAsync(Booking()));
    }

    [Theory]
    [InlineData("", true)]               // no vendor template configured yet
    [InlineData("vendor_new_booking", false)]   // disabled
    public async Task Send_skips_when_unconfigured_or_disabled(string template, bool enabled)
    {
        var handler = new Handler();
        // enabled=false case uses a configured template; the empty-template case falls back to nothing only if the customer template is absent.
        var config = enabled ? Config(template) : Config(template, enabled: false);
        if (template.Length == 0)
            config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ChaticoWhatsApp:Url"] = "https://x.test", ["ChaticoWhatsApp:AccessToken"] = "T", ["ChaticoWhatsApp:Expire"] = "1", ["ChaticoWhatsApp:AuthSignature"] = "S" }).Build();

        Assert.False(await Create(handler, config).SendBookingConfirmedAsync(Booking()));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Send_skips_when_the_vendor_has_no_number()
    {
        var handler = new Handler();
        var booking = Booking();
        booking.ContactPersonMobile = null;

        Assert.False(await Create(handler, Config()).SendBookingConfirmedAsync(booking));
        Assert.Equal(0, handler.Calls);
    }

    private static VendorBookingWhatsAppService Create(Handler handler, IConfiguration configuration) =>
        new(new HttpClient(handler), configuration, NullLogger<VendorBookingWhatsAppService>.Instance);

    private sealed class Handler : HttpMessageHandler
    {
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        public Exception? Throw { get; init; }
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (Throw is not null) throw Throw;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent("{\"status\":\"success\"}") });
        }
    }
}
