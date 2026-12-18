namespace TaxHi.Application.Models.Booking;

/// <summary>
/// Round trip row count; the single C# definition of the rule USP_SaveBookingPayment applies when it inserts the
/// dbo.VehicleBookingDetails rows.
/// <list type="bullet">
/// <item>Start = calendar date of the pickup, end = DropDate, else the calendar date of ReturnDateTime.</item>
/// <item>Rows = max(2, end - start in calendar days): always an outbound row (From -> To) and a return row (To -> From, on the end date); pickup 23rd, return 25th = 2 rows.</item>
/// <item>Only calendar dates are compared, never the time of day.</item>
/// <item>Timezone: wall-clock values in the booking's local time. A UTC-kind value is converted to local first; Unspecified is taken as local.</item>
/// </list>
/// </summary>
public static class RoundTripDays
{
    public const int MinRows = 2;
    public const int MaxDays = 90;

    public static DateTime ToLocalWallClock(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value;

    public static int Count(DateTime pickup, DateOnly? dropDate, DateTime? returnDateTime)
    {
        var start = DateOnly.FromDateTime(ToLocalWallClock(pickup));
        var end = dropDate ?? DateOnly.FromDateTime(ToLocalWallClock(returnDateTime ?? pickup));
        return Math.Max(MinRows, end.DayNumber - start.DayNumber);
    }
}
