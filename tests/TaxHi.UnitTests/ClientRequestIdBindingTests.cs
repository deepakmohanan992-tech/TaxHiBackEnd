using System.Text.Json;
using TaxHi.Application.Models.Booking;

namespace TaxHi.UnitTests;

public class ClientRequestIdBindingTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    private static Guid Bind(string clientRequestIdJson)
        => JsonSerializer.Deserialize<SaveBookingPaymentRequest>($"{{\"clientRequestId\":{clientRequestIdJson},\"name\":\"A\"}}", Options)!.ClientRequestId;

    [Fact]
    public void Standard_guid_is_bound_unchanged()
        => Assert.Equal(Guid.Parse("9bab6239-628f-4f82-98b6-929f4b7c63e8"), Bind("\"9bab6239-628f-4f82-98b6-929f4b7c63e8\""));

    [Fact]
    public void Legacy_token_maps_to_the_same_guid_every_time()
    {
        var first = Bind("\"1796084201346-8n97fuahp23\"");
        Assert.NotEqual(Guid.Empty, first);
        Assert.Equal(first, Bind("\"1796084201346-8n97fuahp23\""));
        Assert.NotEqual(first, Bind("\"1796084201346-8n97fuahp24\""));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    public void Null_or_blank_becomes_empty_so_validation_rejects_it(string json)
        => Assert.Equal(Guid.Empty, Bind(json));

    [Theory]
    [InlineData("123")]
    [InlineData("\"has space and ;\"")]
    public void Unusable_values_fail_with_a_clear_message(string json)
    {
        var ex = Assert.Throws<JsonException>(() => Bind(json));
        Assert.Contains("clientRequestId", ex.Message);
    }
}
