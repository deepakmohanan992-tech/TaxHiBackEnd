using System.Data;
using System.Xml.Linq;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using TaxHi.Application.Models;
using TaxHi.Application.Services;

namespace TaxHi.Infrastructure.Services;

public sealed class ScheduleTravelService(
    IDbConnection connection,
    IGoogleMapsService mapsService,
    IMemoryCache cache,
    ILogger<ScheduleTravelService> logger) : IScheduleTravelService
{
    private const int MaxParallelLookups = 8;
    private static readonly TimeSpan DurationCacheTtl = TimeSpan.FromMinutes(10);

    public async Task<ScheduleCheck?> CheckAsync(ScheduleQuery trip, CancellationToken cancellationToken = default)
    {
        if (trip.PickupDateTime is null && trip.GatewayOrderId is null)
            return null;

        List<ScheduleDrive> drives;
        try
        {
            drives = await GetDrivesAsync(trip, cancellationToken);
        }
        // 2812 = procedure not found: ScheduleAvailability.sql is not deployed yet.
        catch (SqlException ex) when (ex.Number == 2812)
        {
            return null;
        }

        return new ScheduleCheck(trip, await BuildTravelXmlAsync(drives, cancellationToken));
    }

    private async Task<List<ScheduleDrive>> GetDrivesAsync(ScheduleQuery trip, CancellationToken cancellationToken)
    {
        var parameters = new DynamicParameters();
        if (trip.GatewayOrderId is not null)
        {
            parameters.Add("GatewayOrderId", trip.GatewayOrderId, DbType.AnsiString, size: 64);
        }
        else
        {
            parameters.Add("VendorId", trip.VendorId, DbType.Int32);
            parameters.Add("VehicleDetailsId", trip.VehicleDetailsId, DbType.Int32);
            parameters.Add("PickupDateTime", trip.PickupDateTime, DbType.DateTime2);
            parameters.Add("EndDateTime", trip.EndDateTime, DbType.DateTime2);
            parameters.Add("PickupPlaceId", trip.PickupPlaceId?.Trim(), DbType.String, size: 300);
            parameters.Add("PickupLatitude", trip.PickupLatitude, DbType.Decimal, precision: 9, scale: 6);
            parameters.Add("PickupLongitude", trip.PickupLongitude, DbType.Decimal, precision: 9, scale: 6);
            parameters.Add("EndPlaceId", trip.EndPlaceId?.Trim(), DbType.String, size: 300);
            parameters.Add("EndLatitude", trip.EndLatitude, DbType.Decimal, precision: 9, scale: 6);
            parameters.Add("EndLongitude", trip.EndLongitude, DbType.Decimal, precision: 9, scale: 6);
        }

        return (await connection.QueryAsync<ScheduleDrive>(new CommandDefinition(
            commandText: "USP_GetScheduleNeighbours",
            parameters: parameters,
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken))).AsList();
    }

    /// <summary>
    /// &lt;Travel&gt;&lt;Trip Id Minutes/&gt;&lt;/Travel&gt;. Vehicles that dropped at the same place share one route lookup.
    /// </summary>
    private async Task<string> BuildTravelXmlAsync(List<ScheduleDrive> drives, CancellationToken cancellationToken)
    {
        using var slots = new SemaphoreSlim(MaxParallelLookups);
        var byRoute = await Task.WhenAll(drives
            .GroupBy(d => (d.FromLatitude, d.FromLongitude, d.ToLatitude, d.ToLongitude))
            .Select(async route =>
            {
                await slots.WaitAsync(cancellationToken);
                try
                {
                    return (route, Minutes: await MinutesAsync(route.Key, cancellationToken));
                }
                finally
                {
                    slots.Release();
                }
            }));

        return new XElement("Travel", byRoute
            .Where(r => r.Minutes is not null)
            .SelectMany(r => r.route.Select(d => d.TripId).Distinct()
                .Select(id => new XElement("Trip", new XAttribute("Id", id), new XAttribute("Minutes", r.Minutes!.Value)))))
            .ToString(SaveOptions.DisableFormatting);
    }

    private async Task<int?> MinutesAsync((decimal FromLat, decimal FromLng, decimal ToLat, decimal ToLng) r, CancellationToken cancellationToken)
    {
        var key = $"route-min:{r.FromLat:F5},{r.FromLng:F5}>{r.ToLat:F5},{r.ToLng:F5}";
        if (cache.TryGetValue(key, out int cached))
            return cached;

        try
        {
            var duration = await mapsService.GetRouteDurationMinutesAsync(
                (double)r.FromLat, (double)r.FromLng, (double)r.ToLat, (double)r.ToLng, cancellationToken);
            if (duration.Success && duration.Data is >= 0 and <= 100000)
                return cache.Set(key, duration.Data, DurationCacheTtl);

            logger.LogWarning("Route duration unavailable ({ErrorCode}); the vehicle's drive is treated as unknown.", duration.ErrorCode);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Route duration lookup failed; the vehicle's drive is treated as unknown.");
        }

        return null;
    }
}
