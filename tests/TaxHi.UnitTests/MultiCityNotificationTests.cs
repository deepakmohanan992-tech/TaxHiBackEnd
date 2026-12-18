using QuestPDF.Fluent;
using Microsoft.Extensions.Configuration;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;
using TaxHi.Infrastructure.Services;
using TaxHi.Infrastructure.Template;

namespace TaxHi.UnitTests;

public class MultiCityNotificationTests
{
    private static readonly BookingEmailBranding Branding = new("TaxHi", null, null, null, "https://taxhi.example/terms", "1800-000-000", "help@taxhi.example");

    private static readonly IConfiguration Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ChaticoWhatsApp:Url"] = "https://chatico.test/send", ["ChaticoWhatsApp:AccessToken"] = "T",
        ["ChaticoWhatsApp:Expire"] = "1", ["ChaticoWhatsApp:AuthSignature"] = "S", ["ChaticoVendorWhatsApp:TemplateName"] = "t"
    }).Build();

    private static MultiCityLegDto Leg(string from, string to, string date) =>
        new() { PickupCity = from, DropoffCity = to, PickupDate = DateOnly.Parse(date) };

    private static BookingConfirmationEmailDto Booking(string tripType, params MultiCityLegDto[] legs) => new()
    {
        BookingNo = "TH1226-1", VendorName = "Aykyam", CustomerName = "Asha", CustomerPhone = "9876543210", CarType = "Audi A6",
        TripType = tripType, PickupDateTime = new DateTime(2026, 12, 4, 8, 30, 0),
        PickupCity = "Kochi", DropCity = "Alappuzha", PickupLocation = "Cochin Airport", DropLocation = "Alappuzha Beach",
        Legs = legs.Length == 0 ? null : [.. legs]
    };

    private static string[] Bodies(BookingConfirmationEmailDto d) =>
        [BookingVendorConfirmationEmailTemplate.BuildBody(d, Branding), BookingConfirmationEmailTemplate.BuildBody(d, Branding)];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void Emails_carry_no_itinerary_and_show_the_last_location_as_the_destination(int days)
    {
        var legs = new[] { Leg("Kochi", "Munnar", "2026-12-04"), Leg("Munnar", "Thekkady", "2026-12-05"), Leg("Thekkady", "Kumily", "2026-12-06"), Leg("Kumily", "Alappuzha", "2026-12-07") }.Take(days).ToArray();
        var d = Booking("MultiCity", legs);
        d.DropCity = "Munnar"; // the booking's DropCity is the first leg's drop-off
        d.DropLocation = null;
        foreach (var html in Bodies(d))
        {
            Assert.DoesNotContain("Day 1", html);
            Assert.DoesNotContain("Travel dates", html);
            Assert.DoesNotContain("Stay in", html);
            Assert.Contains("Kochi → " + legs[^1].DropoffCity + " (Multi City)", html);
            Assert.Contains("Audi A6", html); // car type stays
        }
    }

    [Fact]
    public void Itinerary_days_are_built_for_one_two_and_many_days_with_gap_days()
    {
        Assert.Single(MultiCityItinerary.Days([Leg("Kochi", "Munnar", "2026-12-04")], new DateTime(2026, 12, 4, 8, 0, 0), "Kochi"));

        var two = MultiCityItinerary.Days([Leg("Kochi", "Munnar", "2026-12-04"), Leg("Munnar", "Thekkady", "2026-12-05")], new DateTime(2026, 12, 4, 8, 0, 0), "Kochi");
        Assert.Equal(["Day 1 (04/dec/2026)", "Day 2 (05/dec/2026)"], two.Select(x => x.Day));
        Assert.Equal("Munnar → Thekkady", two[1].Plan);

        var many = MultiCityItinerary.Days(
            [Leg("Kochi", "Munnar", "2026-12-04"), Leg("Munnar", "Thekkady", "2026-12-05"), Leg("Thekkady", "Alappuzha", "2026-12-07")],
            new DateTime(2026, 12, 4, 8, 0, 0), "Kochi");
        Assert.Equal(4, many.Count);
        Assert.Equal("Stay in Thekkady", many[2].Plan);
        Assert.Equal("Thekkady → Alappuzha", many[3].Plan);
    }

    [Fact]
    public void Invoice_pdf_route_and_itinerary_use_the_last_leg_for_multicity_only()
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        var multi = new BookingInvoiceDto
        {
            BookingNo = "T1", VendorName = "Southern Star", TripType = "MultiCity", FromCity = "Cochin", ToCity = "Munnar",
            PickupLocation = "Cochin Airport, Kerala", DropLocation = "Alappuzha, Kerala, India", VehicleName = "Tempo",
            PickupDateTime = new DateTime(2027, 1, 4, 7, 0, 0), DropDate = new DateTime(2027, 1, 6),
            Legs = [Leg("Cochin Airport, Kerala", "Munnar, Kerala", "2027-01-04"), Leg("Munnar, Kerala", "Thekkady, Kerala", "2027-01-05"), Leg("Thekkady, Kerala", "Alappuzha, Kerala", "2027-01-06")]
        };
        Assert.Equal("Cochin Airport → Alappuzha", TaxHi.Infrastructure.Pdf.InvoicePdfStyle.Route(multi));
        Assert.True(new TaxHi.Infrastructure.Pdf.CustomerInvoiceDocument(multi, new ConfigurationBuilder().Build()).GeneratePdf().Length > 1000);
        Assert.True(new TaxHi.Infrastructure.Pdf.VendorInvoiceDocument(multi, new ConfigurationBuilder().Build()).GeneratePdf().Length > 1000);

        // Any other trip type keeps the FromCity -> ToCity route even if legs were present.
        multi.TripType = "OneWay";
        Assert.Equal("Cochin → Munnar", TaxHi.Infrastructure.Pdf.InvoicePdfStyle.Route(multi));
    }

    [Fact]
    public void Whatsapp_is_a_compact_summary_without_the_per_day_itinerary()
    {
        var d = Booking("MultiCity",
            Leg("Kochi", "Munnar", "2026-12-04"), Leg("Munnar", "Thekkady", "2026-12-05"), Leg("Thekkady", "Alappuzha", "2026-12-06"));
        var values = Variables(d);

        Assert.Equal(10, values.Length);
        Assert.Equal("04/dec/2026 to 06/dec/2026", values[3]);
        Assert.Equal("FROM Kochi", values[5]);
        Assert.Equal("Alappuzha", values[6]);
        Assert.DoesNotContain(values, v => v.Contains("Day 1") || v.Contains("Munnar"));
    }

    [Fact]
    public void Missing_legs_fall_back_to_the_booking_fields()
    {
        var d = Booking("MultiCity");
        var values = Variables(d);
        Assert.Equal("FROM Kochi", values[5]);
        Assert.Equal("Alappuzha Beach", values[6]);
        Assert.Equal("04/dec/2026", values[3]);
        Assert.Empty(MultiCityItinerary.Days(d));
        Assert.DoesNotContain("Day 1", BookingVendorConfirmationEmailTemplate.BuildBody(d, Branding));
    }

    [Fact]
    public void Other_trip_types_are_unchanged()
    {
        var d = Booking("Oneway");
        d.Legs = [Leg("Kochi", "Munnar", "2026-12-04"), Leg("Munnar", "Thekkady", "2026-12-06")];
        var html = BookingVendorConfirmationEmailTemplate.BuildBody(d, Branding);
        Assert.DoesNotContain("Day 1", html);
        Assert.DoesNotContain("Travel dates", html);

        var values = Variables(d);
        Assert.Equal("4 Dec 2026", values[3]);
        Assert.Equal("Cochin Airport", values[5]);
        Assert.Equal("Alappuzha Beach", values[6]);
    }

    private static string[] Variables(BookingConfirmationEmailDto d) =>
        [.. VendorBookingWhatsAppService.BuildPayload(Config, d, "919847012345")["components"]!["body"]!["variables"]!.AsArray().Select(v => v!.GetValue<string>())];
}
