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

/// <summary>Login and account endpoints through the real HTTP pipeline, with the database and SMS faked.</summary>
public class LoginTests
{
    private const string Email = "jane@example.com";

    private sealed class Rig : IDisposable
    {
        public readonly FakeStore Store = new();
        private readonly WebApplicationFactory<Program> _factory;
        public readonly HttpClient Client;

        public Rig()
        {
            _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ApiAudit:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IAuthenticationRepository>();
                    services.RemoveAll<IEmailUserRepository>();
                    services.RemoveAll<IOtpNotifier>();
                    services.AddSingleton<IAuthenticationRepository>(Store);
                    services.AddSingleton<IEmailUserRepository>(Store);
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

    private static JsonElement Data(JsonElement body) => body.GetProperty("data");

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SignInBySms(Rig rig)
    {
        await rig.Post("/api/Authentication/sendOTP", new { mobileNumber = "+91 9876543210", purpose = "Login" });
        return await rig.Post("/api/Authentication/verifyOTP", new { mobileNumber = "+91 9876543210", otp = rig.Store.LastOtp, purpose = "Login" });
    }

    [Fact]
    public async Task Sms_login_still_sends_the_otp_and_returns_the_same_user_shape()
    {
        using var rig = new Rig();

        var sent = await rig.Post("/api/Authentication/sendOTP", new { mobileNumber = "+91 9876543210", purpose = "Login" });
        var verified = await rig.Post("/api/Authentication/verifyOTP", new { mobileNumber = "+91 9876543210", otp = rig.Store.LastOtp, purpose = "Login" });

        Assert.Equal(HttpStatusCode.OK, sent.Status);
        Assert.Equal(HttpStatusCode.OK, verified.Status);
        Assert.Equal(1, rig.Store.SmsSent);
        var user = verified.Body.GetProperty("data").GetProperty("user");
        Assert.Equal("+91 9876543210", user.GetProperty("mobileNumber").GetString());
        Assert.False(user.TryGetProperty("authChannel", out _));
    }

    [Fact]
    public async Task An_existing_email_account_can_still_remove_its_phone_in_account_settings()
    {
        using var rig = new Rig();
        var signedIn = await SignInBySms(rig); // only to obtain an access token for user 5
        var key = EmailOnlyAccount.KeyFor(Email);
        rig.Store.Users[key] = new UserInfoDto { UserId = 5, MobileNumber = "+1 4155550123", Email = Email, Name = "Jane", AuthChannel = "EMAIL_ONLY" };
        rig.Client.DefaultRequestHeaders.Authorization = new("Bearer", Data(signedIn.Body).GetProperty("accessToken").GetString());

        var response = await rig.Client.PutAsJsonAsync("/api/Authentication/updateAccountSettings",
            new { id = 5, name = "Jane", email = Email, phoneNumber = "" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(string.Empty, Data(body).GetProperty("mobileNumber").GetString());
        Assert.Equal(key, Assert.Single(rig.Store.Users.Values).MobileNumber);
    }

    [Theory]
    [InlineData("sendOTP", HttpStatusCode.BadRequest)]
    [InlineData("verifyOTP", HttpStatusCode.BadRequest)]
    [InlineData("register", HttpStatusCode.Unauthorized)] // no registration token
    public async Task Email_sign_in_endpoints_are_available_without_any_setting(string endpoint, HttpStatusCode expected)
    {
        using var rig = new Rig();

        // An empty request is rejected by validation, so nothing is emailed.
        var response = await rig.Client.PostAsJsonAsync($"/api/Authentication/email/{endpoint}", new { });

        Assert.Equal(expected, response.StatusCode);
    }

    private sealed class FakeStore : IAuthenticationRepository, IEmailUserRepository, IOtpNotifier
    {
        private readonly Dictionary<string, string> _otps = [];
        public readonly Dictionary<string, UserInfoDto> Users = [];
        public string? LastOtp;
        public int SmsSent;

        public Task<OtpCreateResult> CreateOtpAsync(string mobileNumber, string purpose, string otpHash, DateTime expires, int maxAttempts, int cooldownSeconds, CancellationToken cancellationToken = default)
        {
            _otps[mobileNumber + purpose] = otpHash;
            return Task.FromResult(new OtpCreateResult { Accepted = true, Expires = expires });
        }

        public Task<OtpVerificationResult> VerifyOtpAsync(string mobileNumber, string purpose, string otpHash, CancellationToken cancellationToken = default)
        {
            var failure = _otps.GetValueOrDefault(mobileNumber + purpose) == otpHash ? null : "OTP_INVALID";
            return Task.FromResult(new OtpVerificationResult { Success = failure is null, FailureCode = failure ?? "" });
        }

        public Task<UserInfoDto?> FindByEmailAsync(string email, CancellationToken cancellationToken = default) =>
            Task.FromResult(Users.Values.FirstOrDefault(u => u.AuthChannel == "EMAIL_ONLY" && u.Email == email));

        // These tests never reach the send limit.
        public Task<OtpSendCount> GetRecentOtpSendCountAsync(string accountKey, string purpose, int windowMinutes, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OtpSendCount());

        public Task<UserInfoDto?> RegisterOrGetAsync(string accountKey, string email, string name, string? phoneNumber, int? vendorId, CancellationToken cancellationToken = default)
        {
            Users[accountKey] = new UserInfoDto { UserId = Users.GetValueOrDefault(accountKey)?.UserId ?? 11, MobileNumber = phoneNumber ?? accountKey, Email = email, Name = name, AuthChannel = "EMAIL_ONLY" };
            return Task.FromResult<UserInfoDto?>(Users[accountKey]);
        }

        Task<bool> IOtpNotifier.SendAsync(string mobileNumber, string purpose, string otp, CancellationToken cancellationToken)
        { SmsSent++; LastOtp = otp; return Task.FromResult(true); }

        public Task<UserInfoDto> RegisterOrGetUserAsync(string mobileNumber, int? vendorId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UserInfoDto { UserId = 5, MobileNumber = mobileNumber });
        public Task SaveRefreshTokenAsync(long userId, string tokenHash, DateTime expires, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<UserInfoDto?> UpdateUserAsync(long userId, string mobileNumber, string name, string? email, int? vendorId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<UserInfoDto?> GetAuthUserDetailsAsync(long? userId, string? mobileNumber, CancellationToken cancellationToken = default) =>
            Task.FromResult(Users.Values.FirstOrDefault(u => userId is null ? u.MobileNumber == mobileNumber : u.UserId == userId));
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
