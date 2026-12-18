
using System.Globalization;
using Microsoft.Extensions.Configuration;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using TaxHi.Application.Models.Booking;

namespace TaxHi.Infrastructure.Pdf;

/// <summary>
/// Look and shared building blocks of the customer and vendor invoice PDFs
/// (same visual language).
/// </summary>
internal static class InvoicePdfStyle
{
    public const string Page = "#FFF7EA";
    public const string Card = "#FFFEFC";
    public const string Accent = "#3F6B5C";
    public const string AccentLine = "#A0D0C1";
    public const string Rule = "#EDE6DA";
    public const string Ink = "#252525";
    public const string Muted = "#7A7A7A";
    public const string Band = "#F3F8F6";

    private static readonly CultureInfo Culture = BuildCulture();

    // ------------------------------------------------------------
    // PDF TEXT NORMALIZATION
    // ------------------------------------------------------------

    /// <summary>
    /// Normalizes unsupported full-width punctuation characters
    /// before rendering dynamic text in QuestPDF.
    /// </summary>
    public static string NormalizePdfText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        return text
            .Replace('\uFF08', '(')
            .Replace('\uFF09', ')');
    }

    // ------------------------------------------------------------
    // PAGE FRAME
    // ------------------------------------------------------------

    /// <summary>
    /// Cream page with a centred white card; body fills the card.
    /// </summary>
    public static void Frame(
        IDocumentContainer container,
        Action<ColumnDescriptor> body) =>
        container.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.Margin(0);
            page.PageColor(Page);

            page.DefaultTextStyle(t =>
                t.FontSize(9.5f)
                 .FontColor(Ink)
                 .LineHeight(1.35f));

            page.Content()
                .PaddingVertical(24)
                .AlignCenter()
                .Width(430)
                .Background(Card)
                .PaddingHorizontal(34)
                .PaddingVertical(28)
                .Column(body);
        });

    // ------------------------------------------------------------
    // HEADER
    // ------------------------------------------------------------

    public static void Wordmark(
        ColumnDescriptor col,
        string brand,
        byte[]? logo) =>
        col.Item().AlignCenter().Element(c =>
        {
            if (logo is { Length: > 0 })
                c.Height(34).Image(logo).FitHeight();
            else
                c.Text(NormalizePdfText(brand))
                    .FontSize(22)
                    .FontColor(Accent)
                    .LetterSpacing(0.04f);
        });

    public static void Eyebrow(
        ColumnDescriptor col,
        string text,
        bool center = true,
        float top = 0) =>
        col.Item()
            .PaddingTop(top)
            .Element(c =>
                (center ? c.AlignCenter() : c)
                    .Text(NormalizePdfText(text).ToUpperInvariant())
                    .FontSize(7.5f)
                    .Bold()
                    .FontColor(Accent)
                    .LetterSpacing(0.12f));

    public static void Heading(
        ColumnDescriptor col,
        string text,
        float size = 19) =>
        col.Item()
            .PaddingTop(6)
            .AlignCenter()
            .Text(NormalizePdfText(text))
            .FontSize(size)
            .FontColor(Ink)
            .AlignCenter();

    // ------------------------------------------------------------
    // VEHICLE IMAGE
    // ------------------------------------------------------------

    /// <summary>
    /// Vehicle photo, or a quiet placeholder band naming the vehicle
    /// when there is none / it is unreadable.
    /// </summary>
    public static void Hero(
        ColumnDescriptor col,
        byte[]? image,
        string? caption)
    {
        col.Item().PaddingTop(16).Element(c =>
        {
            if (image is { Length: > 0 })
            {
                QuestPDF.Infrastructure.Image? decoded = null;

                try
                {
                    decoded = QuestPDF.Infrastructure.Image.FromBinaryData(image);
                }
                catch
                {
                    // Not a decodable image: fall through to the placeholder.
                }

                if (decoded is not null)
                {
                    c.Height(150).Image(decoded).FitArea();
                    return;
                }
            }

            c.Height(80)
                .Background(Band)
                .AlignCenter()
                .AlignMiddle()
                .Text(NormalizePdfText(
                    string.IsNullOrWhiteSpace(caption)
                        ? "Vehicle"
                        : caption))
                .FontSize(11)
                .FontColor(Accent);
        });
    }

    // ------------------------------------------------------------
    // DATE BAND
    // ------------------------------------------------------------

    /// <summary>
    /// Two-cell band between hairlines (pickup | drop).
    /// </summary>
    public static void DateBand(
        ColumnDescriptor col,
        string leftLabel,
        DateTime? left,
        string rightLabel,
        DateTime? right,
        string? footnote = null) =>
        col.Item()
            .PaddingTop(18)
            .BorderTop(0.75f)
            .BorderBottom(0.75f)
            .BorderColor(AccentLine)
            .Column(c =>
            {
                c.Item().Row(r =>
                {
                    r.RelativeItem()
                        .Element(x => DateCell(x, leftLabel, left));

                    r.ConstantItem(0.75f).Background(Rule);

                    r.RelativeItem()
                        .Element(x => DateCell(x, rightLabel, right));
                });

                if (!string.IsNullOrWhiteSpace(footnote))
                {
                    c.Item()
                        .PaddingBottom(8)
                        .AlignCenter()
                        .Text(NormalizePdfText(footnote))
                        .FontSize(8)
                        .FontColor(Muted);
                }
            });

    private static void DateCell(
        IContainer c,
        string label,
        DateTime? value) =>
        c.PaddingVertical(12).Column(k =>
        {
            k.Item()
                .AlignCenter()
                .Text(NormalizePdfText(label).ToUpperInvariant())
                .FontSize(7)
                .Bold()
                .FontColor(Accent)
                .LetterSpacing(0.12f);

            k.Item()
                .PaddingTop(4)
                .AlignCenter()
                .Text(value is { } v ? Date(v) : "—")
                .FontSize(14)
                .FontColor(Ink);

            k.Item()
                .PaddingTop(3)
                .AlignCenter()
                .Text(value is { } t ? Time(t) : "")
                .FontSize(8.5f)
                .FontColor(Muted);
        });

    // ------------------------------------------------------------
    // SECTIONS
    // ------------------------------------------------------------

    public static void Section(
        ColumnDescriptor col,
        string title,
        float top = 22) =>
        col.Item()
            .PaddingTop(top)
            .PaddingBottom(6)
            .Text(NormalizePdfText(title).ToUpperInvariant())
            .FontSize(7.5f)
            .Bold()
            .FontColor(Accent)
            .LetterSpacing(0.12f);

    // ------------------------------------------------------------
    // DETAIL
    // ------------------------------------------------------------

    /// <summary>
    /// One "label ... value" line with a hairline;
    /// skipped (or dashed) when the value is empty.
    /// </summary>
    public static void Detail(
        ColumnDescriptor col,
        string label,
        string? value,
        bool bold = false,
        bool skipIfEmpty = false)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (skipIfEmpty)
                return;

            value = "—";
        }

        col.Item()
            .BorderBottom(0.5f)
            .BorderColor(Rule)
            .PaddingVertical(5)
            .Row(r =>
            {
                r.RelativeItem(44)
                    .Text(NormalizePdfText(label))
                    .FontSize(9)
                    .FontColor(Muted);

                var t = r.RelativeItem(56)
                    .Text(NormalizePdfText(value))
                    .FontSize(9);

                if (bold)
                    t.SemiBold();
            });
    }

    // ------------------------------------------------------------
    // AMOUNT
    // ------------------------------------------------------------

    /// <summary>
    /// Right-aligned money line; negative amounts print as "- INR x".
    /// </summary>
    public static void Amount(
        ColumnDescriptor col,
        string label,
        decimal amount,
        bool bold = false,
        bool muted = false,
        float size = 9,
        bool rule = false) =>
        col.Item().Element(c =>
        {
            if (rule)
                c = c.BorderBottom(0.5f).BorderColor(Rule);

            c.PaddingVertical(4).Row(r =>
            {
                var l = r.RelativeItem()
                    .Text(NormalizePdfText(label))
                    .FontSize(size);

                var v = r.ConstantItem(120)
                    .AlignRight()
                    .Text(Money(amount))
                    .FontSize(size);

                if (bold)
                {
                    l.SemiBold();
                    v.SemiBold();
                }

                if (muted)
                {
                    l.FontColor(Muted);
                    v.FontColor(Muted);
                }
            });
        });

    // ------------------------------------------------------------
    // PARAGRAPH
    // ------------------------------------------------------------

    public static void Paragraph(
        ColumnDescriptor col,
        string text,
        float top = 8,
        bool muted = false) =>
        col.Item()
            .PaddingTop(top)
            .Text(NormalizePdfText(text))
            .FontSize(9)
            .FontColor(muted ? Muted : Ink);

    // ------------------------------------------------------------
    // NOTES
    // ------------------------------------------------------------

    public static void NoteGroup(
        ColumnDescriptor col,
        string title,
        IEnumerable<string> lines)
    {
        col.Item()
            .PaddingTop(8)
            .Text(NormalizePdfText(title))
            .FontSize(9)
            .SemiBold();

        foreach (var line in lines.Where(
            l => !string.IsNullOrWhiteSpace(l)))
        {
            col.Item()
                .PaddingTop(2)
                .Row(r =>
                {
                    r.ConstantItem(10)
                        .Text("•")
                        .FontColor(Muted);

                    r.RelativeItem()
                        .Text(NormalizePdfText(line))
                        .FontSize(8.5f)
                        .FontColor(Muted);
                });
        }
    }

    // ------------------------------------------------------------
    // CONTACT
    // ------------------------------------------------------------

    public static void ContactBand(
        ColumnDescriptor col,
        string message,
        string? email,
        string? phone) =>
        col.Item()
            .PaddingTop(20)
            .Background(Band)
            .Padding(14)
            .Column(c =>
            {
                c.Item()
                    .Text(NormalizePdfText(message))
                    .FontSize(9);

                var contact = string.Join(
                    "   ·   ",
                    new[] { email, phone }
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .Select(NormalizePdfText));

                if (contact.Length > 0)
                {
                    c.Item()
                        .PaddingTop(6)
                        .Text(contact)
                        .FontSize(8.5f)
                        .FontColor(Accent);
                }
            });

    // ------------------------------------------------------------
    // FOOTER
    // ------------------------------------------------------------

    public static void Footer(
        ColumnDescriptor col,
        string closing,
        string brand,
        IConfiguration cfg)
    {
        col.Item()
            .PaddingTop(24)
            .AlignCenter()
            .Text(NormalizePdfText(closing))
            .FontSize(9);

        var lines = new[]
        {
            brand,
            cfg["Invoice:CompanyAddress"],
            cfg["Invoice:Website"]
        }
        .Where(s => !string.IsNullOrWhiteSpace(s))
        .Select(NormalizePdfText);

        col.Item()
            .PaddingTop(12)
            .AlignCenter()
            .Text(string.Join("\n", lines))
            .FontSize(7.5f)
            .FontColor(Muted)
            .AlignCenter();
    }

    // ------------------------------------------------------------
    // SHARED WORDING / DATA HELPERS
    // ------------------------------------------------------------

    public static string Brand(IConfiguration cfg) =>
        cfg["Invoice:CompanyName"] is { Length: > 0 } v
            ? NormalizePdfText(v)
            : "TaxHi";

    public static string? FirstSegment(string? place) =>
        string.IsNullOrWhiteSpace(place)
            ? null
            : NormalizePdfText(place.Split(',')[0].Trim());

    public static string Route(BookingInvoiceDto d) =>
        d.Legs is { Count: > 0 } legs && TaxHi.Application.Models.TripModes.Normalize(d.TripType) == TaxHi.Application.Models.TripModes.MultiCity
            ? $"{FirstSegment(legs[0].PickupCity) ?? FirstSegment(d.FromCity) ?? FirstSegment(d.PickupLocation) ?? "—"} → " +
              $"{FirstSegment(legs[^1].DropoffCity) ?? FirstSegment(d.DropLocation) ?? FirstSegment(d.ToCity) ?? "—"}"
            : RouteDefault(d);

    private static string RouteDefault(BookingInvoiceDto d) =>
        $"{FirstSegment(d.FromCity) ?? FirstSegment(d.PickupLocation) ?? "—"} → " +
        $"{FirstSegment(d.ToCity) ?? FirstSegment(d.DropLocation) ?? "—"}";

    /// <summary>MultiCity only: the travel dates and every day of the itinerary. Adds nothing for any other trip type or without legs.</summary>
    public static void Itinerary(ColumnDescriptor col, BookingInvoiceDto d)
    {
        if (TaxHi.Application.Models.TripModes.Normalize(d.TripType) != TaxHi.Application.Models.TripModes.MultiCity || d.Legs is not { Count: > 0 } legs)
            return;

        var days = TaxHi.Infrastructure.Template.MultiCityItinerary.Days(legs, d.PickupDateTime, legs[0].PickupCity);
        if (days.Count == 0) return;

        Section(col, "Itinerary", top: 26);
        var start = d.PickupDateTime is { } p ? DateOnly.FromDateTime(p) : legs[0].PickupDate;
        var end = legs.LastOrDefault(l => l.PickupDate.HasValue)?.PickupDate;
        if (start is { } s)
            Detail(col, "Travel dates", end is { } e && e > s
                ? $"{TaxHi.Infrastructure.Template.MultiCityItinerary.FormatDate(s)} to {TaxHi.Infrastructure.Template.MultiCityItinerary.FormatDate(e)}"
                : TaxHi.Infrastructure.Template.MultiCityItinerary.FormatDate(s));
        foreach (var (day, plan) in days)
            Detail(col, day, NormalizePdfText(plan));
    }

    public static string? TripTypeText(string? tripType) =>
        tripType?.Trim().ToLowerInvariant() switch
        {
            "oneway" or "one-way" or "one way" => "One-way",
            "roundtrip" or "round-trip" or "round trip" => "Round trip",
            "multicity" or "multi city" or "multi-city" => "Multi City",
            null or "" => null,
            _ => NormalizePdfText(tripType)
        };

    public static string TripDetail(BookingInvoiceDto d) =>
        TripTypeText(d.TripType) is { } type
            ? $"{Route(d)} ({type})"
            : Route(d);

    /// <summary>
    /// Drop-off moment: the return time on round trips,
    /// else the drop date.
    /// </summary>
    public static DateTime? DropMoment(BookingInvoiceDto d) =>
        d.ReturnDateTime is { } r && r != d.PickupDateTime
            ? r
            : d.DropDate;

    // ------------------------------------------------------------
    // FORMATTING
    // ------------------------------------------------------------

    public static string Money(decimal amount)
    {
        var text = Math.Abs(amount).ToString(
            amount % 1 == 0 ? "N0" : "N2",
            Culture);

        return amount < 0
            ? $"- INR {text}"
            : $"INR {text}";
    }

    public static string Date(DateTime v) =>
        v.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);

    public static string Time(DateTime v) =>
        v.ToString("hh:mm tt", CultureInfo.InvariantCulture);

    public static string LongDate(DateTime v) =>
        v.ToString("ddd, d MMM yyyy", CultureInfo.InvariantCulture);

    public static IEnumerable<string> ExtraKmLines(BookingInvoiceDto d)
    {
        yield return d.IncludedKilometres is > 0 && d.ExtraKmRate is > 0
            ? $"Distance beyond {d.IncludedKilometres.Value.ToString("0.##", CultureInfo.InvariantCulture)} km is charged at INR {d.ExtraKmRate.Value.ToString("N2", Culture)} per km."
            : "Distance beyond the included kilometres is charged at the applicable per-km rate.";

        yield return "Inter-state taxes,toll charges and parking fees are not included in the fare.";
    }

    // ------------------------------------------------------------
    // CULTURE
    // ------------------------------------------------------------

    private static CultureInfo BuildCulture()
    {
        try
        {
            return CultureInfo.GetCultureInfo("en-IN");
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InvariantCulture;
        }
    }
}
