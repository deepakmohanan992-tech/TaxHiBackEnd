using TaxHi.Infrastructure.Common;

namespace TaxHi.UnitTests;

public class GatewayResponseTests
{
    [Theory]
    [InlineData("{\"status\":\"error\",\"message\":\"Invalid signature\"}", true)]
    [InlineData("{\"success\":false}", true)]
    [InlineData("{\"error\":\"token expired\"}", true)]
    [InlineData("{\"status\":\"success\",\"messageId\":\"1\"}", false)]
    [InlineData("{\"success\":true,\"error\":null}", false)]
    [InlineData("OK", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IndicatesFailure_spots_error_bodies_returned_with_http_200(string? body, bool expected) =>
        Assert.Equal(expected, GatewayResponse.IndicatesFailure(body));
}
