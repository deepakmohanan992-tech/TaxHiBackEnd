using TaxHi.Application.Models.Authentication;
using TaxHi.Infrastructure.Helpers;

namespace TaxHi.UnitTests;

public class EmailOnlyAccountTests
{
    [Theory]
    [InlineData("jane@example.com")]
    [InlineData("someone.long+tag123@sub.example.co.uk")]
    public void Account_key_fits_the_column_and_can_never_be_dialled(string email)
    {
        var key = EmailOnlyAccount.KeyFor(email);

        Assert.Equal(20, key.Length);
        Assert.True(EmailOnlyAccount.IsKey(key));
        Assert.False(MobileNumberHelper.IsValidMobile(key));
        Assert.Empty(MobileNumberHelper.ToSmsRecipient(key));
    }

    [Fact]
    public void Account_key_ignores_case_and_spacing_and_differs_between_addresses()
    {
        Assert.Equal(EmailOnlyAccount.KeyFor("jane@example.com"), EmailOnlyAccount.KeyFor("  Jane@Example.COM "));
        Assert.NotEqual(EmailOnlyAccount.KeyFor("jane@example.com"), EmailOnlyAccount.KeyFor("john@example.com"));
        Assert.False(EmailOnlyAccount.IsKey("+91 9876543210"));
    }
}
