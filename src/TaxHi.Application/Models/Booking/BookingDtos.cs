using System.Text.Json.Serialization;

namespace TaxHi.Application.Models.Booking;

public sealed class SaveBookingPaymentRequest
{
    /// <summary>Client-generated GUID, one per genuine booking submission. Reuse it for double-clicks and retries.</summary>
    [JsonConverter(typeof(ClientRequestIdJsonConverter))]
    public Guid ClientRequestId { get; init; }

    // Customer
    public int UserId { get; init; } // internal because the API controller extracts it from the token
    public string Name { get; init; } = string.Empty;
    public string PhoneNumber { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string? AlternateEmail { get; init; }
    public bool HasGST { get; init; }
    public string? GSTNumber { get; init; }
    public string? GSTCompanyName { get; init; }

    // Trip
    public string TripType { get; init; } = string.Empty;
    public int? FromCityId { get; init; }
    public int? ToCityId { get; init; }
    public string? Route { get; set; }
    public DateTime PickupDateTime { get; init; }
    public DateTime? ReturnDateTime { get; set; }
    /// <summary>Set by the booking service, never by the client: the route duration behind ReturnDateTime.</summary>
    [JsonIgnore] public int? ReturnRouteMinutes { get; set; }
    public DateOnly? DropDate { get; set; }
    /// <summary>RoundTrip only, optional: when the return journey starts on the return date ("HH:mm:ss"). Ignored for other trip types.</summary>
    public TimeOnly? DropTime { get; set; }
    public string PickupLocation { get; set; } = string.Empty;
    public string DropLocation { get; set; } = string.Empty;
    /// <summary>Optional pickup coordinates, used for the vendor's maximum pickup distance when RouteDetails is not sent. Not stored.</summary>
    public decimal? PickupLatitude { get; init; }
    public decimal? PickupLongitude { get; init; }

    // Vehicle
    public int VendorId { get; init; }
    public int VehicleId { get; init; }
    public int VehicleDetailsId { get; init; }
    public int VehicleCategoryId { get; init; }
    public int VehicleBrandId { get; init; }
    public string VehicleName { get; init; } = string.Empty;
    public string? FuelType { get; init; }

    // Payment / fare
    public string PaymentOption { get; init; } = string.Empty; // PartPay | FullPay
    public string? CouponCode { get; init; }
    public decimal DiscountAmount { get; init; }
    public decimal BaseFare { get; init; }
    public decimal DriverAllowance { get; init; }
    public decimal AddOnsTotalAmount { get; init; }
    public decimal GSTAmount { get; init; }
    /// <summary>The PlatformAmount returned by availableCabListing, passed back unchanged. Never recalculated here; included in TotalFare. Omitted = 0.</summary>
    public decimal PlatformAmount { get; init; }
    public decimal TotalFare { get; init; }
    public decimal PayableNowAmount { get; init; }
    public decimal BalancePayableAmount { get; init; }
    public decimal AirportCharges { get; init; }
    public List<BookingAddOnDto>? AddOns { get; init; }

    // Optional Local package (Oneway / RoundTrip / Local). Only LocalPackageId is needed; everything else the client sends
    // is checked against the database and never trusted: the package is validated for the vendor + vehicle category,
    // TotalCalculatedKm (from availableCabListing) must not exceed the package km, and BaseFare / GSTAmount must be the package's.
    public int? LocalPackageId { get; init; }
    public decimal? TotalCalculatedKm { get; init; }
    public string? PackageName { get; init; }
    public decimal? PackageHours { get; init; }
    public decimal? PackageKms { get; init; }
    public decimal? PackageRate { get; init; }

    /// <summary>Optional Google route details (from api/Maps/ComputeRoute). Stored separately; never affects fare or billing distance.</summary>
    public TaxHi.Application.Models.Maps.BookingRouteDetailsDto? RouteDetails { get; init; }

    /// <summary>MultiCity only (TripType = MultiCity): the ordered legs, stored apart from the booking row. Required with at least one leg for MultiCity; ignored for every other trip type.</summary>
    public List<TaxHi.Application.Models.MultiCityLegDto>? Legs { get; init; }

    /// <summary>MultiCity only: every selected leg as one ordered VehicleBookingDetails row (city, date, start / end time). When omitted for a MultiCity booking it is built from <see cref="Legs"/>. Ignored (and never sent to the database) for every other trip type.</summary>
    public List<MultiCityBookingLegDto>? MultiCityLegs { get; set; }

    // MultiCity only: the yard-to-yard distances the fare was calculated on, as availableCabListing returned them for the
    // selected vehicle (TotalCalculatedKm above is the total). Stored with the legs; ignored for every other trip type.
    public decimal? CustomerJourneyKm { get; init; }
    public int? YardId { get; init; }
    public decimal? YardToPickupKm { get; init; }
    public decimal? YardReturnKm { get; init; }
}

/// <summary>MultiCity booking details (TaxHiBEBookingMultiCity + TaxHiBEBookingLegs): the ordered legs and the km the fare was calculated on.</summary>
public sealed class MultiCityBookingDto
{
    public int LegCount { get; set; }
    /// <summary>Yard -> Leg 1 pickup -> every drop-off in order -> Yard.</summary>
    public decimal? TotalCalculatedKm { get; set; }
    /// <summary>Leg 1 pickup -> ... -> last drop-off.</summary>
    public decimal? CustomerJourneyKm { get; set; }
    public int? YardId { get; set; }
    public decimal? YardToPickupKm { get; set; }
    public decimal? YardReturnKm { get; set; }
    public List<TaxHi.Application.Models.MultiCityLegDto> Legs { get; set; } = [];
}

public sealed class BookingAddOnDto
{
    public int AddOnId { get; init; }
    public string AddOnName { get; init; } = string.Empty;
    public string PriceType { get; init; } = string.Empty;
    public decimal UnitPrice { get; init; }
    public decimal CalculatedAmount { get; init; }
}

public sealed class SaveBookingPaymentResponse
{
    public long BookingId { get; set; }
    public string? BookingNo { get; set; }
    public long BookingPaymentId { get; set; }
    public string BookingStatus { get; set; } = "Pending";
    public string PaymentStatus { get; set; } = "Pending";
    public DateTime? HoldExpiresAt { get; set; }
    /// <summary>True when this ClientRequestId was already processed and the original booking is returned.</summary>
    public bool IsDuplicateRequest { get; set; }
    public decimal TotalFare { get; set; }
    public decimal PayableNowAmount { get; set; }
    public decimal BalancePayableAmount { get; set; }

    /// <summary>True when the invoice PDF exists. False means it can be retried; the booking itself is unaffected.</summary>
    public bool InvoiceGenerated { get; set; }
    /// <summary>Authenticated download URL of the invoice PDF; null when <see cref="InvoiceGenerated"/> is false.</summary>
    public string? InvoiceUrl { get; set; }

    /// <summary>The validated package the booking was made with; omitted when none was selected.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public BookingPackageDto? Package { get; set; }

    /// <summary>MultiCity only: the stored legs and km of the booking; omitted for every other trip type.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public MultiCityBookingDto? MultiCity { get; set; }
}

/// <summary>Server-computed, rounded amounts passed to the repository.</summary>
public sealed record BookingAmounts(decimal TotalFare, decimal PayableNowAmount, decimal BalancePayableAmount);

/// <summary>One booking card, as returned by USP_GetUserBookings.</summary>
public sealed class BookingDto
{
    public long BookingId { get; set; }
    public string? BookingNo { get; set; }
    public string BookingStatus { get; set; } = string.Empty;

    // Date & time
    public DateTime PickupDateTime { get; set; }
    public DateTime? DropDate { get; set; }
    /// <summary>RoundTrip only: the drop time the customer chose; omitted when none was stored.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public TimeSpan? DropTime { get; set; }

    // Trip & route
    public string? TripType { get; set; }
    public string? Route { get; set; }
    public string? PickupLocation { get; set; }
    public string? DropLocation { get; set; }

    // Vehicle
    public int? VehicleId { get; set; }
    public int? VehicleDetailsId { get; set; }
    public string? VehicleName { get; set; }

    // Fare & payment summary
    public decimal BookingAmount { get; set; }
    /// <summary>Sum of successful payments only.</summary>
    public decimal AdvancePaidAmount { get; set; }
    public decimal BalanceDueAmount { get; set; }

    /// <summary>The booking's own vendor contact (TransportVendorMaster.ContactPersonMobile); null when none is stored.</summary>
    public string? VendorContactNumber { get; set; }

    // UI action flags
    public bool CanCancel { get; set; }
    public bool CanEdit { get; set; }

    /// <summary>The package the booking was made with; omitted when none was selected.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public BookingPackageDto? Package { get; set; }

    /// <summary>MultiCity only: the ordered legs and km of the booking; omitted for every other trip type.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public MultiCityBookingDto? MultiCity { get; set; }
}

/// <summary>Paginated bookings of one tab plus pagination metadata and the Upcoming/Current/History tab counts.</summary>
public sealed class BookingListResponseDto
{
    public string Mode { get; set; } = string.Empty;
    public int CurrentPage { get; set; }
    public int PageSize { get; set; }
    public int TotalRecords { get; set; }
    public int TotalPages { get; set; }
    public int UpcomingCount { get; set; }
    public int CurrentCount { get; set; }
    public int HistoryCount { get; set; }
    public IReadOnlyList<BookingDto> Items { get; set; } = [];
}

// ------------------------------------------------------------------ Razorpay payment flow

/// <summary>Returned by CreateOrder; everything the React checkout needs. Never contains the key secret.</summary>
public sealed class RazorpayOrderResponse
{
    public string KeyId { get; set; } = string.Empty;
    public string OrderId { get; set; } = string.Empty;
    /// <summary>Amount in paise.</summary>
    public long Amount { get; set; }
    public string Currency { get; set; } = "INR";
    /// <summary>The booking number (also used as the Razorpay receipt).</summary>
    public string BookingReference { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public DateTime? HoldExpiresAt { get; set; }
}

public sealed class VerifyRazorpayPaymentRequest
{
    [JsonPropertyName("razorpay_payment_id")] public string RazorpayPaymentId { get; init; } = string.Empty;
    [JsonPropertyName("razorpay_order_id")] public string RazorpayOrderId { get; init; } = string.Empty;
    [JsonPropertyName("razorpay_signature")] public string RazorpaySignature { get; init; } = string.Empty;
}

public sealed class PaymentVerificationResponse
{
    public long BookingId { get; set; }
    public string? BookingNo { get; set; }
    public string BookingStatus { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal AmountPaid { get; set; }
    public decimal BalancePayableAmount { get; set; }
    /// <summary>True when this payment had already been processed (repeat call, or the webhook got there first).</summary>
    public bool AlreadyProcessed { get; set; }
    public bool InvoiceGenerated { get; set; }
    public string? InvoiceUrl { get; set; }

    /// <summary>The package the booking was made with; omitted when none was selected.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public BookingPackageDto? Package { get; set; }
}

/// <summary>Whether the Razorpay webhook has confirmed an order yet. Polled by the frontend before it shows the booking confirmation.</summary>
public sealed class RazorpayWebhookStatusResponse
{
    public bool IsConfirmed { get; set; }
    /// <summary>Confirmed | Pending | Failed</summary>
    public string Status { get; set; } = "Pending";
    public string? EventType { get; set; }
    public string? Outcome { get; set; }
    public string GatewayOrderId { get; set; } = string.Empty;
    public string? GatewayPaymentId { get; set; }
}

/// <summary>Row returned by usp_GetRazorpayWebhookPaymentStatus.</summary>
public sealed class RazorpayWebhookEventStatus
{
    public bool IsConfirmed { get; set; }
    public string? LatestEventType { get; set; }
    public string? LatestOutcome { get; set; }
    public string? GatewayOrderId { get; set; }
    public string? GatewayPaymentId { get; set; }
}

/// <summary>Latest payment attempt of a booking, as read by USP_GetBookingPaymentContext.</summary>
public sealed class BookingPaymentContext
{
    public long BookingId { get; set; }
    public string BookingNo { get; set; } = string.Empty;
    public int UserId { get; set; }
    public string BookingStatus { get; set; } = string.Empty;
    public DateTime? HoldExpiresAt { get; set; }
    public decimal TotalFare { get; set; }
    public decimal BalancePayableAmount { get; set; }
    public long BookingPaymentId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal PaymentAmount { get; set; }
    public string? PaymentGatewayOrderId { get; set; }
    public string? PaymentGatewayPaymentId { get; set; }
}

/// <summary>Outcome of USP_ConfirmBookingGatewayPayment / USP_FailBookingGatewayPayment.</summary>
public sealed class GatewayPaymentResult
{
    /// <summary>Confirmed | AlreadyProcessed | DuplicateEvent | Failed | Ignored | OrderNotFound | AmountMismatch | PaymentIdConflict | RefundRequired</summary>
    public string Outcome { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public int UserId { get; set; }
    public string? BookingNo { get; set; }
    public string? BookingStatus { get; set; }
    public string? PaymentStatus { get; set; }
    public decimal AmountPaid { get; set; }
    public decimal BalancePayableAmount { get; set; }
}

/// <summary>The customer closed / cancelled the payment window. Only the booking id is trusted; the user comes from the token.</summary>
public sealed class CancelPaymentRequest
{
    public long BookingId { get; init; }
    /// <summary>Optional short reason shown in the payment record (cancelled, closed, ...); never used for any decision.</summary>
    public string? Reason { get; init; }
}

public sealed class PaymentCancellationResponse
{
    public long BookingId { get; set; }
    public string? BookingNo { get; set; }
    public string BookingStatus { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    /// <summary>True when the vehicle hold was released by this call (or had already been released).</summary>
    public bool Released { get; set; }
    /// <summary>True when the gateway showed the payment had actually succeeded; the booking is then confirmed, not released.</summary>
    public bool AlreadyPaid { get; set; }
}

// ------------------------------------------------------------------ Cancellation

public sealed class CancelBookingRequest
{
    public long BookingId { get; init; }
    /// <summary>Optional safety check: when supplied it must be the trip that belongs to the booking.</summary>
    public string BookingNo { get; init; }
    public string Reason { get; init; } = string.Empty;
    /// <summary>Required when <see cref="Reason"/> is "Other": the customer's own words.</summary>
    public string? Remarks { get; init; }
    /// <summary>6-digit OTP sent by SendCancellationOtp. Mandatory: no booking is cancelled without it.</summary>
    public string Otp { get; init; } = string.Empty;
}

public sealed class SendCancellationOtpRequest
{
    public long BookingId { get; init; }
}

public sealed class CancelBookingResponse
{
    public long BookingId { get; set; }
    public string? BookingNo { get; set; }
    public string BookingStatus { get; set; } = "Cancelled";
    public DateTime CancelledDate { get; set; }
    public decimal RefundAmount { get; set; }
    /// <summary>NotApplicable | Pending (refund is due and will be paid manually by the accounts team)</summary>
    public string RefundStatus { get; set; } = "NotApplicable";
    public string? RefundMessage { get; set; }
}

/// <summary>Read model of USP_GetBookingCancellationContext.</summary>
public sealed class BookingCancellationContext
{
    public long BookingId { get; set; }
    public string BookingNo { get; set; } = string.Empty;
    public long UserId { get; set; }
    public int VendorId { get; set; }
    public string BookingStatus { get; set; } = string.Empty;
    public DateTime? PickupDateTime { get; set; }
    public long? BookingPaymentId { get; set; }
    /// <summary>Amount of the successful payment; 0 when nothing was paid.</summary>
    public decimal AmountPaid { get; set; }
    public string? PaymentGateway { get; set; }
    public string? PaymentGatewayPaymentId { get; set; }
}

/// <summary>Vendor-specific booking configuration with its inclusions and exclusions.</summary>
public sealed class VendorConfigurationResponse
{
    public decimal ReturnTripRatePerc { get; set; }
    public bool IsPartialPaymentAllowed { get; set; }
    public decimal PartialPaymentPerc { get; set; }
    public List<string> Inclusions { get; set; } = [];
    public List<string> Exclusions { get; set; } = [];
}

/// <summary>Row of the first result set of USP_GetVendorConfiguration.</summary>
public sealed class VendorConfig
{
    public decimal? ReturnTripRatePerc { get; set; }
    public bool? IsPartialPaymentAllowed { get; set; }
    public decimal? PartialPaymentPerc { get; set; }
}

/// <summary>Row of the second result set of USP_GetVendorConfiguration. ItemType 1 = inclusion, 2 = exclusion.</summary>
public sealed class VendorItem
{
    public int ItemType { get; set; }
    public string ItemText { get; set; } = string.Empty;
}

/// <summary>Result row of sp_CancelBooking. Outcome: Cancelled | NotFound | TripMismatch | NotCancellable.</summary>
public sealed class BookingCancellationResult
{
    public string Outcome { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public string? BookingNo { get; set; }
    public int VendorId { get; set; }
    public string? PreviousStatus { get; set; }
    public decimal RefundAmount { get; set; }
    public string RefundStatus { get; set; } = "NotApplicable";
    public DateTime? CancelledDateUtc { get; set; }
}

/// <summary>One MultiCity leg as saved into dbo.VehicleBookingDetails (one row per leg, in OrderNo order).</summary>
public sealed class MultiCityBookingLegDto
{
    /// <summary>1-based position of the leg; omitted = its position in the list.</summary>
    public int? OrderNo { get; set; }
    public int? PickUpCityId { get; set; }
    public string? PickUpCity { get; set; }
    public int? DropCityId { get; set; }
    public string? DropCity { get; set; }
    public DateOnly? JourneyDate { get; set; }
    /// <summary>HH:mm (24-hour). Omitted = the booking's pickup time.</summary>
    public string? StartingTime { get; set; }
    /// <summary>HH:mm (24-hour). Omitted = the booking's return time.</summary>
    public string? EndingTime { get; set; }
}
