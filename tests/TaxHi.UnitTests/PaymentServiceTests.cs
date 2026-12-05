using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class PaymentServiceTests
{
    private const string KeySecret = "test_key_secret";
    private const string WebhookSecret = "test_webhook_secret";

    private static string Sign(string payload, string secret) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();

    private sealed class Fixture
    {
        public FakeRepo Repo = new();
        public FakeBookingService Bookings = new();
        public FakeHandler Http = new();
        public FakeInvoices Invoices = new();
        public FakeEmails Emails = new();
        public PaymentService Service;

        public FakeHandler Health = new();

        public Fixture(string keyId = "rzp_test_abc", string? webhookUrl = null)
        {
            Service = new PaymentService(
                new HttpClient(Http) { BaseAddress = new Uri("https://api.razorpay.test/v1/") },
                Bookings, Repo, Invoices, Emails,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Razorpay:KeyId"] = keyId, ["Razorpay:KeySecret"] = KeySecret, ["Razorpay:WebhookSecret"] = WebhookSecret, ["Razorpay:ApiBaseUrl"] = "https://api.razorpay.test/v1/", ["Razorpay:WebhookUrl"] = webhookUrl }).Build(),
                NullLogger<PaymentService>.Instance,
                new FakeHttpClientFactory(Health));
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ThrowingHandler(Exception ex) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw ex;
    }

    // ------------------------------------------------------------ webhook availability check
    private const string WebhookUrl = "https://hooks.example.test/api/Payment/razorpay/RazorpayWebhook";

    [Fact]
    public async Task CreateOrder_WebhookHealthy_ContinuesAndProbesHealthEndpoint()
    {
        var f = new Fixture(webhookUrl: WebhookUrl);
        f.Repo.Context = Ctx();
        var response = await f.Service.CreateOrderAsync(new SaveBookingPaymentRequest(), 7);

        Assert.True(response.Success);
        Assert.Equal(1, f.Health.Calls);
        Assert.Equal("/api/Payment/razorpay/RazorpayWebhook/health", f.Health.LastPath);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task CreateOrder_WebhookNon2xx_BlocksOrder(HttpStatusCode status)
    {
        var f = new Fixture(webhookUrl: WebhookUrl);
        f.Health.Status = status;
        f.Repo.Context = Ctx();
        var response = await f.Service.CreateOrderAsync(new SaveBookingPaymentRequest(), 7);

        Assert.False(response.Success);
        Assert.Equal(503, response.StatusCode);
        Assert.Equal("PAYMENT_WEBHOOK_UNAVAILABLE", response.ErrorCode);
        Assert.Equal(0, f.Http.Calls);          // no Razorpay order
        Assert.Equal(0, f.Bookings.SaveCalls);  // no booking hold either
        Assert.DoesNotContain("hooks.example.test", response.Message);
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(TaskCanceledException))] // timeout
    public async Task CreateOrder_WebhookConnectionFailureOrTimeout_BlocksOrder(Type exceptionType)
    {
        var f = new Fixture(webhookUrl: WebhookUrl);
        var failing = new FakeHttpClientFactory(new ThrowingHandler((Exception)Activator.CreateInstance(exceptionType)!));
        var service = new PaymentService(new HttpClient(f.Http) { BaseAddress = new Uri("https://api.razorpay.test/v1/") },
            f.Bookings, f.Repo, f.Invoices, f.Emails,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Razorpay:KeyId"] = "k", ["Razorpay:KeySecret"] = KeySecret, ["Razorpay:WebhookUrl"] = WebhookUrl }).Build(),
            NullLogger<PaymentService>.Instance, failing);

        var response = await service.CreateOrderAsync(new SaveBookingPaymentRequest(), 7);

        Assert.Equal("PAYMENT_WEBHOOK_UNAVAILABLE", response.ErrorCode);
        Assert.Equal(0, f.Http.Calls);
    }

    // ------------------------------------------------------------ create order
    [Theory]
    [InlineData("FullPay", 12000.50, 1200050)]
    [InlineData("PartPay", 3000.13, 300013)]
    public async Task CreateOrder_UsesServerStoredAmountInPaise(string option, double payable, long expectedPaise)
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(paymentAmount: (decimal)payable);
        var response = await f.Service.CreateOrderAsync(new SaveBookingPaymentRequest { PaymentOption = option, PayableNowAmount = 1m }, 7);

        Assert.True(response.Success);
        Assert.Equal(expectedPaise, response.Data!.Amount);       // client-sent PayableNowAmount (1) is ignored
        Assert.Equal("INR", response.Data.Currency);
        Assert.Equal("rzp_test_abc", response.Data.KeyId);
        Assert.Equal("order_NEW1", response.Data.OrderId);
        Assert.Equal("T1126-1", response.Data.BookingReference);
        Assert.Contains($"\"amount\":{expectedPaise}", f.Http.LastBody);
        Assert.Contains("\"receipt\":\"T1126-1\"", f.Http.LastBody);
    }

    [Fact]
    public async Task CreateOrder_DuplicateRequest_ReusesExistingOrder()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(orderId: "order_EXISTING");
        var response = await f.Service.CreateOrderAsync(new SaveBookingPaymentRequest(), 7);

        Assert.Equal("order_EXISTING", response.Data!.OrderId);
        Assert.Equal(0, f.Http.Calls);                              // no second Razorpay order
    }

    [Fact]
    public async Task CreateOrder_RaceLoser_ReturnsWinningOrder()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx();
        f.Repo.WinningOrderId = "order_WINNER";
        var response = await f.Service.CreateOrderAsync(new SaveBookingPaymentRequest(), 7);
        Assert.Equal("order_WINNER", response.Data!.OrderId);
    }

    [Fact]
    public async Task CreateOrder_ForeignBooking_Is404()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(userId: 99);
        var response = await f.Service.CreateOrderAsync(new SaveBookingPaymentRequest(), 7);
        Assert.Equal(404, response.StatusCode);
    }

    [Theory]
    [InlineData("Success", "Pending", "ALREADY_PAID")]
    [InlineData("Pending", "Confirmed", "ALREADY_PAID")]
    [InlineData("Pending", "Cancelled", "BOOKING_NOT_PAYABLE")]
    public async Task CreateOrder_NotPayable_Is409(string payment, string booking, string code)
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(paymentStatus: payment, bookingStatus: booking);
        var response = await f.Service.CreateOrderAsync(new SaveBookingPaymentRequest(), 7);
        Assert.Equal(409, response.StatusCode);
        Assert.Equal(code, response.ErrorCode);
    }

    [Fact]
    public async Task CreateOrder_ExpiredHold_Is409()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(hold: DateTime.Now.AddMinutes(-1));
        var response = await f.Service.CreateOrderAsync(new SaveBookingPaymentRequest(), 7);
        Assert.Equal("BOOKING_HOLD_EXPIRED", response.ErrorCode);
    }

    [Fact]
    public async Task CreateOrder_GatewayDown_Is502_AndNothingStored()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx();
        f.Http.Status = HttpStatusCode.InternalServerError;
        var response = await f.Service.CreateOrderAsync(new SaveBookingPaymentRequest(), 7);
        Assert.Equal(502, response.StatusCode);
        Assert.Equal(0, f.Repo.SetOrderCalls);
    }

    [Fact]
    public async Task CreateOrder_BookingValidationFailure_IsPassedThrough()
    {
        var f = new Fixture();
        f.Bookings.Result = new CommonResponse<SaveBookingPaymentResponse> { Success = false, StatusCode = 400, Message = "bad", ErrorCode = "TOTAL_FARE_MISMATCH" };
        var response = await f.Service.CreateOrderAsync(new SaveBookingPaymentRequest(), 7);
        Assert.Equal("TOTAL_FARE_MISMATCH", response.ErrorCode);
        Assert.Equal(0, f.Http.Calls);
    }

    [Fact]
    public async Task CreateOrder_VehicleAlreadyReserved_IsPassedThrough()
    {
        var f = new Fixture();
        f.Bookings.Result = new CommonResponse<SaveBookingPaymentResponse> { Success = false, StatusCode = 400, ErrorCode = "VEHICLE_ALREADY_RESERVED" };
        Assert.Equal("VEHICLE_ALREADY_RESERVED", (await f.Service.CreateOrderAsync(new SaveBookingPaymentRequest(), 7)).ErrorCode);
    }

    [Fact]
    public async Task CreateOrder_NotConfigured_Is503()
    {
        var f = new Fixture(keyId: "");
        Assert.Equal(503, (await f.Service.CreateOrderAsync(new SaveBookingPaymentRequest(), 7)).StatusCode);
    }

    // ------------------------------------------------------------ verify
    [Fact]
    public async Task Verify_InvalidSignature_IsRejected_AndNothingConfirmed()
    {
        var f = new Fixture();
        var response = await f.Service.VerifyPaymentAsync(Verify("order_1", "pay_1", Sign("order_1|pay_X", KeySecret)), 7);
        Assert.Equal(400, response.StatusCode);
        Assert.Equal("INVALID_PAYMENT_SIGNATURE", response.ErrorCode);
        Assert.Equal(0, f.Repo.ConfirmCalls);
    }

    [Theory]
    [InlineData("not-hex")]
    [InlineData("")]
    public async Task Verify_MalformedSignature_IsRejected(string signature)
    {
        var f = new Fixture();
        var response = await f.Service.VerifyPaymentAsync(Verify("order_1", "pay_1", signature), 7);
        Assert.False(response.Success);
        Assert.Equal(0, f.Repo.ConfirmCalls);
    }

    [Fact]
    public async Task Verify_SignedWithWrongSecret_IsRejected()
    {
        var f = new Fixture();
        var response = await f.Service.VerifyPaymentAsync(Verify("order_1", "pay_1", Sign("order_1|pay_1", "other")), 7);
        Assert.Equal("INVALID_PAYMENT_SIGNATURE", response.ErrorCode);
    }

    [Fact]
    public async Task Verify_ValidSignature_ConfirmsBookingWithoutClientAmount()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(orderId: "order_1");
        f.Repo.Confirm = Result("Confirmed");
        var response = await f.Service.VerifyPaymentAsync(Verify("order_1", "pay_1", Sign("order_1|pay_1", KeySecret)), 7);

        Assert.True(response.Success);
        Assert.False(response.Data!.AlreadyProcessed);
        Assert.Equal("Confirmed", response.Data.BookingStatus);
        Assert.Null(f.Repo.LastAmountPaise);
        Assert.False(response.Data.InvoiceGenerated);
        Assert.Null(response.Data.InvoiceUrl);
        Assert.Equal(0, f.Emails.Sent); // notifications come only from the webhook
    }

    [Fact]
    public async Task Verify_Duplicate_IsIdempotent()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(orderId: "order_1");
        f.Repo.Confirm = Result("AlreadyProcessed");
        var response = await f.Service.VerifyPaymentAsync(Verify("order_1", "pay_1", Sign("order_1|pay_1", KeySecret)), 7);

        Assert.True(response.Success);
        Assert.True(response.Data!.AlreadyProcessed);
        Assert.Equal(0, f.Emails.Sent);
    }

    [Fact]
    public async Task Verify_OrderOfAnotherUser_Is404_AndNotConfirmed()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(orderId: "order_1", userId: 99);
        var response = await f.Service.VerifyPaymentAsync(Verify("order_1", "pay_1", Sign("order_1|pay_1", KeySecret)), 7);
        Assert.Equal(404, response.StatusCode);
        Assert.Equal(0, f.Repo.ConfirmCalls);
    }

    [Fact]
    public async Task Verify_DifferentPaymentOnPaidOrder_Is409()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(orderId: "order_1");
        f.Repo.Confirm = Result("PaymentIdConflict");
        var response = await f.Service.VerifyPaymentAsync(Verify("order_1", "pay_2", Sign("order_1|pay_2", KeySecret)), 7);
        Assert.Equal(409, response.StatusCode);
    }

    [Fact]
    public async Task Verify_VehicleLostAfterHoldExpiry_ReportsRefundRequired()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(orderId: "order_1");
        f.Repo.Confirm = Result("RefundRequired");
        var response = await f.Service.VerifyPaymentAsync(Verify("order_1", "pay_1", Sign("order_1|pay_1", KeySecret)), 7);
        Assert.Equal("PAYMENT_RECEIVED_BOOKING_UNAVAILABLE", response.ErrorCode);
        Assert.Equal(0, f.Emails.Sent);
    }

    // ------------------------------------------------------------ webhook
    private static string Body(string evt, string order = "order_1", string payment = "pay_1", long amount = 300013) =>
        "{\"event\":\"" + evt + "\",\"payload\":{\"payment\":{\"entity\":{\"id\":\"" + payment + "\",\"order_id\":\"" + order +
        "\",\"amount\":" + amount + ",\"method\":\"upi\",\"error_description\":\"declined\"}}}}";

    [Fact]
    public async Task Webhook_InvalidSignature_Is401_AndNothingProcessed()
    {
        var f = new Fixture();
        var body = Body("payment.captured");
        var response = await f.Service.HandleWebhookAsync(body, Sign(body, "wrong"), "evt_1");
        Assert.Equal(401, response.StatusCode);
        Assert.Equal(0, f.Repo.ConfirmCalls);
    }

    [Theory]
    [InlineData("payment.captured")]
    [InlineData("order.paid")]
    public async Task Webhook_Captured_ConfirmsWithAmountAndEventId(string evt)
    {
        var f = new Fixture();
        f.Repo.Confirm = Result("Confirmed");
        var body = Body(evt);
        var response = await f.Service.HandleWebhookAsync(body, Sign(body, WebhookSecret), "evt_1");

        Assert.True(response.Success);
        Assert.Equal(300013, f.Repo.LastAmountPaise);
        Assert.Equal("evt_1", f.Repo.LastEventId);
        Assert.Equal("upi", f.Repo.LastMethod);
        Assert.True(f.Invoices.LastRegenerate);
        Assert.Equal(evt == "payment.captured" ? 1 : 0, f.Emails.Sent); // only payment.captured notifies
    }

    [Theory]
    [InlineData("AlreadyProcessed", true, 1)]   // verify confirmed first; this is the first captured webhook for the order
    [InlineData("AlreadyProcessed", false, 0)]  // an earlier captured webhook already notified
    [InlineData("DuplicateEvent", true, 0)]     // Razorpay redelivery of the same event
    [InlineData("OrderNotFound", true, 0)]
    [InlineData("Failed", true, 0)]
    public async Task Webhook_Captured_NotifiesOnlyOncePerPayment(string outcome, bool isFirst, int expectedSent)
    {
        var f = new Fixture();
        f.Repo.Confirm = Result(outcome);
        f.Repo.IsFirst = isFirst;
        var body = Body("payment.captured");
        var response = await f.Service.HandleWebhookAsync(body, Sign(body, WebhookSecret), "evt_1");
        Assert.True(response.Success);
        Assert.Equal(expectedSent, f.Emails.Sent);
    }

    // ------------------------------------------------------------ webhook status (polled by the frontend)
    [Theory]
    [InlineData(null, null, false, "Pending")]
    [InlineData("payment.captured", "Confirmed", true, "Confirmed")]
    [InlineData("payment.captured", "AlreadyProcessed", true, "Confirmed")]
    [InlineData("payment.captured", "OrderNotFound", false, "Pending")]
    [InlineData("payment.failed", "Failed", false, "Failed")]
    public async Task WebhookStatus_MapsEventsToStatus(string? eventType, string? outcome, bool confirmed, string expected)
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(orderId: "order_1");
        f.Repo.WebhookStatus = eventType is null ? null
            : new RazorpayWebhookEventStatus { IsConfirmed = confirmed, LatestEventType = eventType, LatestOutcome = outcome, GatewayOrderId = "order_1", GatewayPaymentId = "pay_1" };

        var response = await f.Service.GetWebhookStatusAsync("order_1", 7);

        Assert.True(response.Success);
        Assert.Equal(expected, response.Data!.Status);
        Assert.Equal(expected == "Confirmed", response.Data.IsConfirmed);
    }

    [Fact]
    public async Task WebhookStatus_OrderOfAnotherUser_Is404()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(orderId: "order_1", userId: 99);
        var response = await f.Service.GetWebhookStatusAsync("order_1", 7);
        Assert.Equal(404, response.StatusCode);
    }

    [Fact]
    public async Task Webhook_DuplicateEvent_IsAcknowledged()
    {
        var f = new Fixture();
        f.Repo.Confirm = Result("DuplicateEvent");
        var body = Body("payment.captured");
        var response = await f.Service.HandleWebhookAsync(body, Sign(body, WebhookSecret), "evt_1");
        Assert.True(response.Success);
        Assert.Equal("DuplicateEvent", response.Data);
    }

    [Fact]
    public async Task Webhook_Failed_RecordsFailure()
    {
        var f = new Fixture();
        f.Repo.Fail = Result("Failed");
        var body = Body("payment.failed");
        var response = await f.Service.HandleWebhookAsync(body, Sign(body, WebhookSecret), "evt_2");
        Assert.True(response.Success);
        Assert.Equal(1, f.Repo.FailCalls);
        Assert.Equal(0, f.Repo.ConfirmCalls);
        Assert.Equal(0, f.Emails.Sent);
    }

    [Fact]
    public async Task Webhook_UnknownEvent_IsIgnored()
    {
        var f = new Fixture();
        var body = Body("refund.created");
        var response = await f.Service.HandleWebhookAsync(body, Sign(body, WebhookSecret), "evt_3");
        Assert.True(response.Success);
        Assert.Equal(0, f.Repo.ConfirmCalls + f.Repo.FailCalls);
    }

    [Fact]
    public async Task Webhook_AmountMismatch_IsAcknowledgedNotRetried()
    {
        var f = new Fixture();
        f.Repo.Confirm = Result("AmountMismatch");
        var body = Body("payment.captured", amount: 1);
        var response = await f.Service.HandleWebhookAsync(body, Sign(body, WebhookSecret), "evt_4");
        Assert.True(response.Success);
        Assert.Equal("AmountMismatch", response.Data);
    }

    // ------------------------------------------------------------ helpers / fakes
    private static VerifyRazorpayPaymentRequest Verify(string order, string payment, string sig) =>
        new() { RazorpayOrderId = order, RazorpayPaymentId = payment, RazorpaySignature = sig };

    // ------------------------------------------------------------ cancel / abandon (hold release)
    [Fact]
    public async Task CancelPayment_ReleasesTheHold_WhenNothingWasPaid()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(orderId: "order_1");
        f.Http.Body = "{\"items\":[{\"id\":\"pay_1\",\"status\":\"failed\",\"amount\":300013}]}";
        f.Repo.Cancel = Result("Released");

        var response = await f.Service.CancelPaymentAsync(new CancelPaymentRequest { BookingId = 1 }, 7);

        Assert.True(response.Success);
        Assert.True(response.Data!.Released);
        Assert.False(response.Data.AlreadyPaid);
        Assert.Equal(1, f.Repo.CancelCalls);
        Assert.Equal(0, f.Repo.ConfirmCalls);
    }

    [Fact]
    public async Task CancelPayment_GatewayShowsCapturedPayment_ConfirmsInsteadOfReleasing()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(orderId: "order_1");
        f.Http.Body = "{\"items\":[{\"id\":\"pay_9\",\"status\":\"captured\",\"amount\":300013,\"method\":\"upi\"}]}";

        var response = await f.Service.CancelPaymentAsync(new CancelPaymentRequest { BookingId = 1 }, 7);

        Assert.True(response.Success);
        Assert.True(response.Data!.AlreadyPaid);
        Assert.False(response.Data.Released);
        Assert.Equal(1, f.Repo.ConfirmCalls);
        Assert.Equal(300013, f.Repo.LastAmountPaise);             // the amount comes from the gateway, never the browser
        Assert.Equal(0, f.Repo.CancelCalls);
        Assert.Contains("/orders/order_1/payments", f.Http.LastPath);
    }

    [Fact]
    public async Task CancelPayment_GatewayLookupFails_StillReleasesTheHold()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(orderId: "order_1");
        f.Http.Status = HttpStatusCode.BadGateway;

        var response = await f.Service.CancelPaymentAsync(new CancelPaymentRequest { BookingId = 1 }, 7);

        Assert.True(response.Success);
        Assert.Equal(1, f.Repo.CancelCalls);
    }

    [Fact]
    public async Task CancelPayment_SomeoneElsesBooking_LooksLikeNotFound()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(userId: 99);

        var response = await f.Service.CancelPaymentAsync(new CancelPaymentRequest { BookingId = 1 }, 7);

        Assert.False(response.Success);
        Assert.Equal(404, response.StatusCode);
        Assert.Equal(0, f.Repo.CancelCalls);
    }

    [Fact]
    public async Task CancelPayment_AlreadyPaidBooking_IsNeverReleased()
    {
        var f = new Fixture();
        f.Repo.Context = Ctx(paymentStatus: "Success", bookingStatus: "Confirmed");
        f.Repo.Cancel = Result("AlreadyPaid");

        var response = await f.Service.CancelPaymentAsync(new CancelPaymentRequest { BookingId = 1 }, 7);

        Assert.True(response.Success);
        Assert.True(response.Data!.AlreadyPaid);
        Assert.False(response.Data.Released);
        Assert.Equal(0, f.Http.Calls);                              // nothing to ask the gateway about
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task CancelPayment_RejectsInvalidBookingId(long bookingId)
    {
        var response = await new Fixture().Service.CancelPaymentAsync(new CancelPaymentRequest { BookingId = bookingId }, 7);
        Assert.Equal(400, response.StatusCode);
    }

    private static GatewayPaymentResult Result(string outcome) =>
        new() { Outcome = outcome, BookingId = 1, UserId = 7, BookingNo = "T1126-1", BookingStatus = "Confirmed", PaymentStatus = "Success", AmountPaid = 3000.13m };

    private static BookingPaymentContext Ctx(decimal paymentAmount = 3000.13m, string? orderId = null, int userId = 7,
        string paymentStatus = "Pending", string bookingStatus = "Pending", DateTime? hold = null) => new()
    {
        BookingId = 1, BookingNo = "T1126-1", UserId = userId, BookingStatus = bookingStatus,
        HoldExpiresAt = hold ?? DateTime.Now.AddMinutes(10), PaymentAmount = paymentAmount, PaymentStatus = paymentStatus,
        BookingPaymentId = 11, PaymentGatewayOrderId = orderId
    };

    private sealed class FakeBookingService : IBookingService
    {
        public CommonResponse<SaveBookingPaymentResponse> Result = new() { Success = true, StatusCode = 200, Data = new SaveBookingPaymentResponse { BookingId = 1 } };
        public int SaveCalls;
        public Task<CommonResponse<SaveBookingPaymentResponse>> SaveBookingPaymentAsync(SaveBookingPaymentRequest request, int userId, CancellationToken cancellationToken = default) { SaveCalls++; return Task.FromResult(Result); }
        public Task<CommonResponse<VendorConfigurationResponse>> GetVendorConfigurationAsync(int? vendorId, int? vehicleBrandId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<CommonResponse<BookingListResponseDto>> GetBookingsAsync(int userId, int? vendorId, string? mode, int currentPage, int pageSize, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<CommonResponse<object>> SendCancellationOtpAsync(SendCancellationOtpRequest request, int userId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<CommonResponse<CancelBookingResponse>> CancelBookingAsync(CancelBookingRequest request, int userId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FakeEmails : IBookingConfirmationEmailService
    {
        public int Sent;
        public Task SendBookingConfirmationAsync(long bookingId, long userId, CancellationToken cancellationToken = default)
        { Sent++; return Task.CompletedTask; }
        public Task SendBookingCancellationAsync(long bookingId, long userId, BookingCancellationEmailInfo info, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeInvoices : IBookingInvoiceService
    {
        public bool LastRegenerate;
        public Task<BookingInvoiceResult> EnsureInvoiceAsync(long bookingId, long userId, string? bookingNo = null, bool regenerate = false, CancellationToken cancellationToken = default)
        { LastRegenerate = regenerate; return Task.FromResult(new BookingInvoiceResult { BookingId = bookingId, InvoiceGenerated = true, InvoiceUrl = "/x" }); }
        public string? ResolveExistingInvoicePath(string? storedRelativePath) => null;
        public Task<CommonResponse<BookingInvoiceResult>> RetryInvoiceAsync(long bookingId, long userId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<CommonResponse<BookingInvoiceFile>> GetInvoiceFileAsync(long bookingId, long userId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public int Calls; public string LastBody = "", LastPath = ""; public string? Body; public HttpStatusCode Status = HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++; LastPath = request.RequestUri?.AbsolutePath ?? "";
            LastBody = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(Status) { Content = new StringContent(Body ?? "{\"id\":\"order_NEW1\",\"status\":\"created\"}") };
        }
    }

    private sealed class FakeRepo : IBookingRepository
    {
        public BookingPaymentContext? Context; public string? WinningOrderId;
        public GatewayPaymentResult Confirm = Result("Confirmed"), Fail = Result("Failed");
        public int ConfirmCalls, FailCalls, SetOrderCalls; public long? LastAmountPaise; public string? LastEventId, LastMethod;

        public Task<BookingPaymentContext?> GetPaymentContextAsync(long? bookingId, string? gatewayOrderId, CancellationToken cancellationToken = default) => Task.FromResult(Context);
        public Task<string> SetGatewayOrderAsync(long bookingPaymentId, string gatewayOrderId, CancellationToken cancellationToken = default) { SetOrderCalls++; return Task.FromResult(WinningOrderId ?? gatewayOrderId); }
        public Task<GatewayPaymentResult> ConfirmGatewayPaymentAsync(string gatewayOrderId, string gatewayPaymentId, long? amountPaise, string? paymentMethod, string? eventId, string? eventType, CancellationToken cancellationToken = default)
        { ConfirmCalls++; LastAmountPaise = amountPaise; LastEventId = eventId; LastMethod = paymentMethod; return Task.FromResult(Confirm); }
        public GatewayPaymentResult Cancel = Result("Released"); public int CancelCalls;
        public Task<GatewayPaymentResult> CancelPaymentAttemptAsync(long bookingId, long userId, string? reason, CancellationToken cancellationToken = default) { CancelCalls++; return Task.FromResult(Cancel); }
        public RazorpayWebhookEventStatus? WebhookStatus; public bool IsFirst;
        public Task<RazorpayWebhookEventStatus?> GetRazorpayWebhookStatusAsync(string gatewayOrderId, string? gatewayPaymentId, CancellationToken cancellationToken = default) => Task.FromResult(WebhookStatus);
        public Task<bool> IsFirstCapturedWebhookEventAsync(string gatewayOrderId, string eventId, CancellationToken cancellationToken = default) => Task.FromResult(IsFirst);
        public Task<int> ExpireLapsedHoldsAsync(int graceMinutes, int batchSize, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<GatewayPaymentResult> FailGatewayPaymentAsync(string gatewayOrderId, string? gatewayPaymentId, string? reason, string? eventId, string? eventType, CancellationToken cancellationToken = default) { FailCalls++; return Task.FromResult(Fail); }
        public Task<SaveBookingPaymentResponse> SaveBookingPaymentAsync(SaveBookingPaymentRequest request, int userId, BookingAmounts amounts, string bookingNo, string tripCode, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(VendorConfig? Config, IReadOnlyList<VendorItem> Items)> GetVendorConfigurationAsync(int? vendorId, int? vehicleBrandId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<BookingListResponseDto> GetBookingsAsync(int userId, int? vendorId, string mode, int currentPage, int pageSize, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<BookingCancellationContext?> GetCancellationContextAsync(long bookingId, long userId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<BookingCancellationResult> CancelBookingAsync(long bookingId, long userId, long? tripId, string reason, string? remarks, decimal refundAmount, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
