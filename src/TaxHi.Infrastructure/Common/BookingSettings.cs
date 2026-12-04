using Microsoft.Extensions.Configuration;

namespace TaxHi.Infrastructure.Common;

/// <summary>Typed reads of the "Booking" section of appsettings.json. No second source of values: defaults apply only when a key is absent.</summary>
public static class BookingSettings
{
    /// <summary>How long an unpaid Pending booking reserves the vehicle.</summary>
    public static int HoldDurationMinutes(IConfiguration c) => c.GetValue("Booking:HoldDurationMinutes", 15);

    /// <summary>How long to wait for the per-vehicle application lock before returning 409.</summary>
    public static int LockTimeoutMilliseconds(IConfiguration c) => c.GetValue("Booking:LockTimeoutMilliseconds", 10000);

    /// <summary>How often the background sweeper marks long-lapsed unpaid bookings as Failed. 0 turns the sweeper off.</summary>
    public static int ExpirySweepIntervalSeconds(IConfiguration c) => c.GetValue("Booking:ExpirySweepIntervalSeconds", 60);

    /// <summary>A lapsed hold is only turned into a Failed booking after this long, so a late gateway callback can still be re-validated.</summary>
    public static int ExpiredHoldGraceMinutes(IConfiguration c) => c.GetValue("Booking:ExpiredHoldGraceMinutes", 60);

    /// <summary>Cancelling at least this many hours before pickup refunds the full amount paid.</summary>
    public static int FullRefundHoursBeforePickup(IConfiguration c) => c.GetValue("Booking:FullRefundHoursBeforePickup", 24);

    /// <summary>Cancelling at least this many hours (inside the full-refund window) before pickup refunds PartialRefundPercent.</summary>
    public static int PartialRefundHoursBeforePickup(IConfiguration c) => c.GetValue("Booking:PartialRefundHoursBeforePickup", 12);

    public static decimal PartialRefundPercent(IConfiguration c) => c.GetValue("Booking:PartialRefundPercent", 50m);

    /// <summary>
    /// Platform fee as a percentage of the original fare (top-level key "RazorpayPlatformPercentage", spelled as in appsettings.json).
    /// 0 when the key is absent, so the fee is never applied by accident.
    /// </summary>
    public static decimal RazorpayPlatformPercentage(IConfiguration c) => c.GetValue("RazorpayPlatformPercentage", 0m);
}
