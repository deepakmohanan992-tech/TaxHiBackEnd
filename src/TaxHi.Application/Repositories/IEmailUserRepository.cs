using TaxHi.Application.Models.Authentication;

namespace TaxHi.Application.Repositories;

public interface IEmailUserRepository
{
    /// <summary>The active email-only account for the address; null when there is none. Mobile accounts are never matched.</summary>
    Task<UserInfoDto?> FindByEmailAsync(string email, CancellationToken cancellationToken = default);
    /// <summary>Creates or returns the email-only account; null when that account is disabled.</summary>
    Task<UserInfoDto?> RegisterOrGetAsync(string accountKey, string email, string name, string? phoneNumber, int? vendorId, CancellationToken cancellationToken = default);
    /// <summary>True for an account marked AuthChannel = EMAIL_ONLY.</summary>
    Task<bool> IsEmailOnlyAsync(long userId, CancellationToken cancellationToken = default);
    Task<OtpSendCount> GetRecentOtpSendCountAsync(string accountKey, string purpose, int windowMinutes, CancellationToken cancellationToken = default);
}
