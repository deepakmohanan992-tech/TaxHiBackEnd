using System.Security.Cryptography;
using System.Text;

namespace TaxHi.Application.Models.Authentication;

/// <summary>
/// Accounts that sign in and are contacted by email only, marked AuthChannel = EMAIL_ONLY. MobileNumber holds their
/// optional phone number, or (the column being NOT NULL and UNIQUE) a key derived from the email when there is none.
/// See database/EmailOnlyUsers.sql.
/// </summary>
public static class EmailOnlyAccount
{
    public const string AuthChannel = "EMAIL_ONLY";
    public const string CommunicationChannel = "EMAIL";
    public const string Notice = "All travel-related details will be sent via email only.";
    private const string Prefix = "email:";

    public static bool IsKey(string? mobileNumber) =>
        mobileNumber is not null && mobileNumber.StartsWith(Prefix, StringComparison.Ordinal);

    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    /// <summary>
    /// 20 characters (the width of the OTP procedures' parameter). Letters only after the prefix, so it can never
    /// pass mobile validation or yield digits to an SMS / WhatsApp gateway.
    /// </summary>
    public static string KeyFor(string email)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeEmail(email)));
        return Prefix + string.Concat(hash.Take(14).Select(b => (char)('a' + b % 26)));
    }

    /// <summary>j***@example.com</summary>
    public static string MaskEmail(string email)
    {
        var at = email.IndexOf('@');
        return at <= 0 ? "***" : email[0] + "***" + email[at..];
    }
}
