using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TaxHi.Application.Models.Authentication;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;

namespace TaxHi.IntegrationTests;

/// <summary>The email-only and +91 login endpoints through the real HTTP pipeline, with the database, SMS and SMTP faked.</summary>
public class EmailOnlyLoginTests
{
    private const string Send = "/api/Authentication/email/sendOTP";
    private const string Verify = "/api/Authentication/email/verifyOTP";
    private const string Email = "jane@example.com";

    private sealed class Rig : IDisposable
    {
        public readonly FakeStore Store = new();
        private readonly WebApplicationFactory<Program> _factory;
        public readonly HttpClient Client;

        public Rig(bool enabled = true)
        {
            _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ApiAudit:Enabled", "false");
                builder.UseSetting("Authentication:EmailOnlyLoginEnabled", enabled ? "true" : "false");
                builder.UseSetting("Authentication:EmailOtpMaxSendsPerHour", "3");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IAuthenticationRepository>();
                    services.RemoveAll<IEmailUserRepository>();
                    services.RemoveAll<IEmailOtpSender>();
                    services.RemoveAll<IOtpNotifier>();
                    services.AddSingleton<IAuthenticationRepository>(Store);
                    services.AddSingleton<IEmailUserRepository>(Store);
                    services.AddSingleton<IEmailOtpSender>(Store);
                    services.AddSingleton<IOtpNotifier>(Store);
                });
            });
            Client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> Post(string url, object body)
        {
            var response = await Client.PostAsJsonAsync(url, body);
            return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
        }

        public void Dispose() => _factory.Dispose();
    }

    private static string Code(JsonElement body) => body.GetProperty("errorCode").GetString()!;
    private const string Register = "/api/Authentication/email/register";

    private static object Otp(string? otp, string email = Email) => new { email, otp };
    private static object Profile(string token, string name = "Jane", string? phone = null) => new { registrationToken = token, name, phoneNumber = phone };
    private static JsonElement Data(JsonElement body) => body.GetProperty("data");

    /// <summary>Send and verify the code, returning the verification result.</summary>
    private static async Task<JsonElement> VerifyEmail(Rig rig, string email = Email)
    {
        await rig.Post(Send, new { email });
        var verified = await rig.Post(Verify, Otp(rig.Store.LastOtp, email.Trim().ToLowerInvariant()));
        Assert.Equal(HttpStatusCode.OK, verified.Status);
        return Data(verified.Body);
    }

    [Fact]
    public async Task Email_alone_is_enough_to_send_an_otp()
    {
        using var rig = new Rig();

        var sent = await rig.Post(Send, new { email = " Jane@Example.com " });

        Assert.Equal(HttpStatusCode.OK, sent.Status);
        Assert.Equal(Email, rig.Store.SentTo);
        Assert.Equal(0, rig.Store.SmsSent);
        Assert.Empty(rig.Store.Users);
    }

    [Fact]
    public async Task Existing_email_is_signed_in_by_the_otp_without_a_form()
    {
        using var rig = new Rig();
        var key = EmailOnlyAccount.KeyFor(Email);
        rig.Store.Users[key] = new UserInfoDto { UserId = 11, MobileNumber = key, Email = Email, Name = "Jane", AuthChannel = "EMAIL_ONLY" };

        var data = await VerifyEmail(rig);

        Assert.NotEmpty(data.GetProperty("accessToken").GetString()!);
        Assert.Equal("EMAIL_ONLY", data.GetProperty("user").GetProperty("authChannel").GetString());
        Assert.Equal(string.Empty, data.GetProperty("user").GetProperty("mobileNumber").GetString()); // the placeholder stays inside the API
        Assert.False(data.TryGetProperty("registrationToken", out _));
    }

    [Fact]
    public async Task New_email_gets_a_registration_token_and_Update_saves_and_signs_in()
    {
        using var rig = new Rig();

        var verified = await VerifyEmail(rig);
        Assert.True(verified.GetProperty("registrationRequired").GetBoolean());
        Assert.False(verified.TryGetProperty("accessToken", out _));
        Assert.Empty(rig.Store.Users);

        var token = verified.GetProperty("registrationToken").GetString()!;
        var saved = await rig.Post(Register, Profile(token, phone: "+1 (415) 555-0123"));

        Assert.Equal(HttpStatusCode.OK, saved.Status);
        Assert.NotEmpty(Data(saved.Body).GetProperty("accessToken").GetString()!);
        var user = Assert.Single(rig.Store.Users.Values);
        Assert.Equal((Email, "Jane", "+1 4155550123"), (user.Email, user.Name, user.MobileNumber));
    }

    [Fact]
    public async Task Deleting_the_phone_in_account_settings_removes_it()
    {
        using var rig = new Rig();
        var token = (await VerifyEmail(rig)).GetProperty("registrationToken").GetString()!;
        var saved = await rig.Post(Register, Profile(token, phone: "+1 415 555 0123"));
        rig.Client.DefaultRequestHeaders.Authorization = new("Bearer", Data(saved.Body).GetProperty("accessToken").GetString());

        var response = await rig.Client.PutAsJsonAsync("/api/Authentication/updateAccountSettings",
            new { id = 11, name = "Jane", email = Email, phoneNumber = "" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(string.Empty, Data(body).GetProperty("mobileNumber").GetString());
        Assert.Equal(EmailOnlyAccount.KeyFor(Email), Assert.Single(rig.Store.Users.Values).MobileNumber);
    }

    [Fact]
    public async Task Repeating_Update_does_not_create_a_second_account()
    {
        using var rig = new Rig();
        var token = (await VerifyEmail(rig)).GetProperty("registrationToken").GetString()!;

        await Task.WhenAll(rig.Post(Register, Profile(token)), rig.Post(Register, Profile(token)));

        Assert.Single(rig.Store.Users);
    }

    [Fact]
    public async Task The_registration_token_cannot_be_forged_or_used_as_an_access_token()
    {
        using var rig = new Rig();
        var token = (await VerifyEmail(rig)).GetProperty("registrationToken").GetString()!;

        var forged = await rig.Post(Register, Profile(token[..^4] + "AAAA"));
        rig.Client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        var protectedCall = await rig.Client.PostAsJsonAsync("/api/Authentication/revokeToken", new { refreshToken = "x" });

        Assert.Equal("REGISTRATION_EXPIRED", Code(forged.Body));
        Assert.Equal(HttpStatusCode.Unauthorized, protectedCall.StatusCode);
        Assert.Empty(rig.Store.Users);
    }

    [Theory]
    [InlineData("", null, "INVALID_NAME")]
    [InlineData("Jane", "4155550123", "INVALID_PHONE")]
    [InlineData("Jane", "+1 abc", "INVALID_PHONE")]
    [InlineData("Jane", "+14155550123", "INVALID_PHONE")] // no space: the country code cannot be told apart
    [InlineData("Jane", "+91 9876543210", "INVALID_PHONE")]
    public async Task Invalid_profile_details_are_not_saved(string name, string? phone, string code)
    {
        using var rig = new Rig();
        var token = (await VerifyEmail(rig)).GetProperty("registrationToken").GetString()!;

        var response = await rig.Post(Register, Profile(token, name, phone));

        Assert.Equal(code, Code(response.Body));
        Assert.Empty(rig.Store.Users);
    }

    [Fact]
    public async Task A_number_belonging_to_another_account_is_refused()
    {
        using var rig = new Rig();
        rig.Store.Users["other"] = new UserInfoDto { UserId = 3, MobileNumber = "+1 4155550123", Email = "other@example.com" };
        var token = (await VerifyEmail(rig)).GetProperty("registrationToken").GetString()!;

        var response = await rig.Post(Register, Profile(token, phone: "+1 415 555 0123"));

        Assert.Equal("PHONE_NUMBER_IN_USE", Code(response.Body));
        Assert.Single(rig.Store.Users);
    }

    [Fact]
    public async Task No_branch_still_sends_the_sms_otp_and_returns_the_same_user_shape()
    {
        using var rig = new Rig();

        var sent = await rig.Post("/api/Authentication/sendOTP", new { mobileNumber = "+91 9876543210", purpose = "Login" });
        var verified = await rig.Post("/api/Authentication/verifyOTP", new { mobileNumber = "+91 9876543210", otp = rig.Store.LastOtp, purpose = "Login" });

        Assert.Equal(HttpStatusCode.OK, sent.Status);
        Assert.Equal(HttpStatusCode.OK, verified.Status);
        Assert.Equal(1, rig.Store.SmsSent);
        Assert.Null(rig.Store.SentTo);
        var user = verified.Body.GetProperty("data").GetProperty("user");
        Assert.Equal("+91 9876543210", user.GetProperty("mobileNumber").GetString());
        Assert.False(user.TryGetProperty("authChannel", out _));
    }

    [Theory]
    [InlineData("not-an-email")]
    [InlineData("a@b")]
    public async Task Invalid_email_is_rejected_and_nothing_is_sent(string email)
    {
        using var rig = new Rig();

        var response = await rig.Post(Send, new { email });

        Assert.Equal("INVALID_EMAIL", Code(response.Body));
        Assert.Null(rig.Store.LastOtp);
    }

    [Theory]
    [InlineData("OTP_INVALID", "INVALID_OTP", HttpStatusCode.Unauthorized)]
    [InlineData("OTP_EXPIRED", "OTP_EXPIRED", HttpStatusCode.Unauthorized)]
    [InlineData("OTP_MAX_ATTEMPTS", "MAX_ATTEMPTS_EXCEEDED", HttpStatusCode.TooManyRequests)]
    public async Task Wrong_expired_or_exhausted_otp_does_not_register_or_sign_in(string failure, string code, HttpStatusCode status)
    {
        using var rig = new Rig();
        rig.Store.VerifyFailure = failure;

        var response = await rig.Post(Verify, Otp("000000"));

        Assert.Equal(status, response.Status);
        Assert.Equal(code, Code(response.Body));
        Assert.Empty(rig.Store.Users);
    }

    [Fact]
    public async Task Resend_is_refused_during_the_cooldown()
    {
        using var rig = new Rig();
        rig.Store.InCooldown = true;

        var response = await rig.Post(Send, new { email = Email });

        Assert.Equal(HttpStatusCode.TooManyRequests, response.Status);
        Assert.Equal("OTP_RATE_LIMITED", Code(response.Body));
        Assert.Null(rig.Store.LastOtp);
    }

    [Fact]
    public async Task Resend_limit_per_email_is_enforced()
    {
        using var rig = new Rig();
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await rig.Post(Send, new { email = Email })).Status);

        var response = await rig.Post(Send, new { email = Email });

        Assert.Equal(HttpStatusCode.TooManyRequests, response.Status);
        Assert.Equal("OTP_RESEND_LIMIT", Code(response.Body));
    }

    [Fact]
    public async Task Requests_are_rate_limited_per_client()
    {
        using var rig = new Rig();
        for (var i = 0; i < 5; i++)
            await rig.Post(Send, new { email = $"user{i}@example.com" });

        var response = await rig.Post(Send, new { email = "user6@example.com" });

        Assert.Equal("TOO_MANY_REQUESTS", Code(response.Body));
    }

    [Fact]
    public async Task With_the_flag_off_the_email_endpoints_are_unavailable()
    {
        using var rig = new Rig(enabled: false);

        Assert.Equal("EMAIL_LOGIN_DISABLED", Code((await rig.Post(Send, new { email = Email })).Body));
        Assert.Equal("EMAIL_LOGIN_DISABLED", Code((await rig.Post(Verify, Otp("123456"))).Body));
        Assert.Null(rig.Store.LastOtp);
    }

    private sealed class FakeStore : IAuthenticationRepository, IEmailUserRepository, IEmailOtpSender, IOtpNotifier
    {
        private readonly Dictionary<string, string> _otps = [];
        private readonly List<string> _created = [];
        public readonly Dictionary<string, UserInfoDto> Users = [];
        public string? LastOtp;
        public string? SentTo;
        public string? VerifyFailure;
        public bool InCooldown;
        public int SmsSent;

        public Task<OtpCreateResult> CreateOtpAsync(string mobileNumber, string purpose, string otpHash, DateTime expires, int maxAttempts, int cooldownSeconds, CancellationToken cancellationToken = default)
        {
            if (InCooldown) return Task.FromResult(new OtpCreateResult { RetryAfterSeconds = 30 });
            _otps[mobileNumber + purpose] = otpHash;
            _created.Add(mobileNumber + purpose);
            return Task.FromResult(new OtpCreateResult { Accepted = true, Expires = expires });
        }

        public Task<OtpVerificationResult> VerifyOtpAsync(string mobileNumber, string purpose, string otpHash, CancellationToken cancellationToken = default)
        {
            var failure = VerifyFailure ?? (_otps.GetValueOrDefault(mobileNumber + purpose) == otpHash ? null : "OTP_INVALID");
            return Task.FromResult(new OtpVerificationResult { Success = failure is null, FailureCode = failure ?? "" });
        }

        public Task<OtpSendCount> GetRecentOtpSendCountAsync(string accountKey, string purpose, int windowMinutes, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OtpSendCount { SendCount = _created.Count(k => k == accountKey + purpose), RetryAfterSeconds = 60 });

        public Task<UserInfoDto?> RegisterOrGetAsync(string accountKey, string email, string name, string? phoneNumber, int? vendorId, CancellationToken cancellationToken = default)
        {
            Users[accountKey] = new UserInfoDto { UserId = 11, MobileNumber = phoneNumber ?? accountKey, Email = email, Name = name, AuthChannel = "EMAIL_ONLY" };
            return Task.FromResult<UserInfoDto?>(Users[accountKey]);
        }

        Task<bool> IEmailOtpSender.SendAsync(string email, string purpose, string otp, CancellationToken cancellationToken)
        { SentTo = email; LastOtp = otp; return Task.FromResult(true); }

        Task<bool> IOtpNotifier.SendAsync(string mobileNumber, string purpose, string otp, CancellationToken cancellationToken)
        { SmsSent++; LastOtp = otp; return Task.FromResult(true); }

        public Task<UserInfoDto> RegisterOrGetUserAsync(string mobileNumber, int? vendorId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UserInfoDto { UserId = 5, MobileNumber = mobileNumber });
        public Task SaveRefreshTokenAsync(long userId, string tokenHash, DateTime expires, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<UserInfoDto?> UpdateUserAsync(long userId, string mobileNumber, string name, string? email, int? vendorId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<UserInfoDto?> GetAuthUserDetailsAsync(long? userId, string? mobileNumber, CancellationToken cancellationToken = default) =>
            Task.FromResult(Users.Values.FirstOrDefault(u => userId is null ? u.MobileNumber == mobileNumber : u.UserId == userId));
        public Task<UserInfoDto?> FindByEmailAsync(string email, CancellationToken cancellationToken = default) =>
            Task.FromResult(Users.Values.FirstOrDefault(u => u.AuthChannel == "EMAIL_ONLY" && u.Email == email));
        public Task<bool> IsEmailOnlyAsync(long userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Users.Values.Any(u => u.UserId == userId && u.AuthChannel == "EMAIL_ONLY"));
        public Task<UserInfoDto?> GetUserByIdAsync(long userId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<RefreshTokenRecord?> ValidateRefreshTokenAsync(string tokenHash, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<RefreshTokenStatus?> GetRefreshTokenStatusAsync(string tokenHash, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RevokeRefreshTokenAsync(string tokenHash, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<GuestBookingRecord?> GetGuestBookingAsync(string bookingReference, string mobileNumber, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task SaveBookingAccessTokenAsync(long bookingId, string tokenHash, DateTime expires, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> ValidateBookingAccessTokenAsync(string bookingReference, string tokenHash, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<GuestCancellationResult> CancelGuestBookingWithOtpAsync(string bookingReference, string mobileNumber, string purpose, string otpHash, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
