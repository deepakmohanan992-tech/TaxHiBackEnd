using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class CountryCodeServiceTests
{
    // Same shape as countries-list's countries.min.json.
    private const string Body = """
        {
          "US": { "name": "United States", "phone": [1] },
          "AS": { "name": "American Samoa", "phone": [1684] },
          "IN": { "name": "India", "native": "भारत", "phone": [91] },
          "DO": { "name": "Dominican Republic", "phone": [1809, 1829, 1849] },
          "AF": { "name": "Afghanistan", "phone": [93] },
          "AQ": { "name": "Antarctica", "phone": [] },
          "XX": { "phone": [999] },
          "YY": "not an object"
        }
        """;

    private static CountryCodeService Create(FakeHandler handler, IMemoryCache? cache = null, string? url = null) =>
        new(new HttpClient(handler),
            cache ?? new MemoryCache(new MemoryCacheOptions()),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CountryCodesApi:Url"] = url,
                ["CountryCodesApi:CacheHours"] = "24",
                ["CountryCodesApi:HttpTimeoutSeconds"] = "10",
            }).Build(),
            NullLogger<CountryCodeService>.Instance);

    [Fact]
    public async Task Maps_the_external_list_India_first_then_by_name()
    {
        var handler = new FakeHandler { Body = Body };
        var response = await Create(handler, url: "https://example.test/countries.json").GetCountryCodesAsync();

        Assert.True(response.Success);
        Assert.Equal(200, response.StatusCode);
        Assert.Equal(
            ["India (+91)", "Afghanistan (+93)", "American Samoa (+1 684)", "Dominican Republic (+1 809)", "United States (+1)"],
            response.Data!.Select(i => i.Value));
        Assert.Equal([1, 2, 3, 4, 5], response.Data!.Select(i => i.Id));
        Assert.Equal("https://example.test/countries.json", handler.LastUri!.ToString());
    }

    [Fact]
    public async Task Uses_the_default_url_when_none_is_configured()
    {
        var handler = new FakeHandler { Body = Body };
        await Create(handler).GetCountryCodesAsync();
        Assert.Equal(CountryCodeService.DefaultUrl, handler.LastUri!.ToString());
    }

    [Fact]
    public async Task Calls_the_source_once_and_then_serves_the_cache()
    {
        var handler = new FakeHandler { Body = Body };
        var service = Create(handler);

        var first = await service.GetCountryCodesAsync();
        var second = await service.GetCountryCodesAsync();

        Assert.Equal(1, handler.Calls);
        Assert.Equal(first.Data!.Select(i => i.Value), second.Data!.Select(i => i.Value));
        Assert.NotSame(first.Data, second.Data);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}", false)]
    [InlineData(HttpStatusCode.OK, "not json", false)]
    [InlineData(HttpStatusCode.OK, "[]", false)]
    [InlineData(HttpStatusCode.OK, "{}", true)]
    public async Task Returns_503_when_the_source_never_answered_usefully(HttpStatusCode status, string body, bool throws)
    {
        var handler = new FakeHandler { Status = status, Body = body, Throw = throws ? new HttpRequestException("down") : null };
        var response = await Create(handler).GetCountryCodesAsync();

        Assert.False(response.Success);
        Assert.Equal(503, response.StatusCode);
        Assert.Equal("COUNTRY_CODES_UNAVAILABLE", response.ErrorCode);
    }

    [Fact]
    public async Task Serves_the_last_good_list_when_the_source_fails_after_the_cache_expires()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        await Create(new FakeHandler { Body = Body }, cache).GetCountryCodesAsync();
        cache.Remove("lookup:country-codes"); // as if CacheHours had passed

        var down = new FakeHandler { Throw = new HttpRequestException("down") };
        var response = await Create(down, cache).GetCountryCodesAsync();

        Assert.Equal(1, down.Calls);
        Assert.True(response.Success);
        Assert.Equal("India (+91)", response.Data![0].Value);
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public int Calls; public Uri? LastUri;
        public HttpStatusCode Status = HttpStatusCode.OK; public string Body = "{}"; public Exception? Throw;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++; LastUri = request.RequestUri;
            if (Throw is not null) throw Throw;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
        }
    }
}
