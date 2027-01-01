using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;
using TaxHi.Infrastructure.Helpers;
using TaxHi.Infrastructure.Repositories;
using TaxHi.Infrastructure.Services;

namespace TaxHi.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddTaxHiInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Connection string 'DefaultConnection' was not found.");

        // One place for every database command timeout (individual repositories no longer set their own).
        var commandTimeout = DatabaseSettings.CommandTimeoutSeconds(configuration);
        if (commandTimeout is not (> 0 and <= 3600))
            throw new InvalidOperationException("DatabaseSettings:CommandTimeoutSeconds must be between 1 and 3600.");
        Dapper.SqlMapper.Settings.CommandTimeout = commandTimeout;
        services.AddScoped<IDbConnection>(_ => new SqlConnection(connectionString));
        services.AddHttpContextAccessor();
        // Every outgoing web call (maps, payment, webhook check, SMS, WhatsApp) tries IPv4 first; see Ipv4FirstConnector.
        services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(
            () => new SocketsHttpHandler { ConnectCallback = Ipv4FirstConnector.ConnectAsync }));
        services.AddScoped<IUserContext, UserContext>();
        services.AddScoped<ILookupRepository, LookupRepository>();
        services.AddScoped<IVendorService, VendorService>();
        services.AddMemoryCache();
        services.AddScoped<IBookingEngineStateRepository, BookingEngineStateRepository>();
        services.AddScoped<IBookingEngineStateService, BookingEngineStateService>();
        services.AddScoped<IPickupRuleRepository, PickupRuleRepository>();
        services.AddScoped<IPickupRuleService, PickupRuleService>();
        services.AddScoped<ILocalPackageService, LocalPackageService>();
        services.AddScoped<ISearchRepository, SearchRepository>();
        services.AddScoped<IAirportTerminalService, AirportTerminalService>();
        services.AddScoped<IAuthenticationRepository, AuthenticationRepository>();
        services.AddScoped<IAuthenticationService, AuthenticationService>();
        services.AddScoped<IEmailUserRepository, EmailUserRepository>();
        services.AddScoped<IEmailOtpSender, SmtpEmailOtpSender>();
        // Booking:* values are read straight from IConfiguration (see BookingSettings); validated once at startup as before.
        if (BookingSettings.HoldDurationMinutes(configuration) is not (> 0 and <= 1440))
            throw new InvalidOperationException("Booking:HoldDurationMinutes must be between 1 and 1440.");
        if (BookingSettings.LockTimeoutMilliseconds(configuration) is not (>= 0 and <= 120000))
            throw new InvalidOperationException("Booking:LockTimeoutMilliseconds must be between 0 and 120000.");
        if (BookingSettings.RazorpayPlatformPercentage(configuration) is not (>= 0 and <= 100))
            throw new InvalidOperationException("RazorpayPlatformPercentage must be between 0 and 100.");
        services.AddScoped<IBookingRepository, BookingRepository>();
        services.AddScoped<IPickupLimitRepository, PickupLimitRepository>();
        services.AddScoped<IPickupLimitService, PickupLimitService>();
        services.AddScoped<IBookingService, BookingService>();
        services.AddScoped<IBookingInvoiceRepository, BookingInvoiceRepository>();
        services.AddScoped<IBookingInvoiceService, BookingInvoiceService>();
        services.AddScoped<IBookingEmailRepository, BookingEmailRepository>();
        services.AddScoped<IBookingConfirmationEmailService, BookingConfirmationEmailService>();
        services.AddHttpClient<IPaymentService, PaymentService>();
        services.AddHttpClient(PaymentService.WebhookHealthClientName).RemoveAllLoggers();
        services.AddHttpClient<IGoogleMapsService, GoogleMapsService>();
        services.AddScoped<IRouteDistanceService, RouteDistanceService>();
        services.AddScoped<IScheduleTravelService, ScheduleTravelService>();
        services.AddScoped<IYardDistanceService, YardDistanceService>();
        services.AddScoped<IPickupWindowService, PickupWindowService>();
        services.AddScoped<ITripContextService, TripContextService>();
        services.AddScoped<IAvailableCabListingService, AvailableCabListingService>();
        services.AddScoped<IVehicleFilterOptionsService, VehicleFilterOptionsService>();
        services.AddScoped<IBookingRouteRepository, BookingRouteRepository>();
        services.AddScoped<IBookingLegRepository, BookingLegRepository>();
        services.AddScoped<IBookingPackageRepository, BookingPackageRepository>();
        // OTP SMS via Chatico (reads the ChaticoSms section of appsettings.json). Default HttpClient logging is removed so the request URL (which carries the credentials) is never logged.
        services.AddHttpClient<IOtpNotifier, ChaticoOtpNotifier>().RemoveAllLoggers();
        services.AddHttpClient<IBookingConfirmationSmsService, BookingConfirmationSmsService>().RemoveAllLoggers();
        services.AddHttpClient<IBookingConfirmationWhatsAppService, BookingConfirmationWhatsAppService>().RemoveAllLoggers();
        services.AddHttpClient<IVendorBookingWhatsAppService, VendorBookingWhatsAppService>().RemoveAllLoggers();
        services.AddHttpClient<IBookingCancellationWhatsAppService, BookingCancellationWhatsAppService>().RemoveAllLoggers();
        services.AddHttpClient<IBookingCancellationSmsService, BookingCancellationSmsService>().RemoveAllLoggers();
        // Centralized API audit: the middleware only enqueues; a background writer persists (see database/ApiTransactionAudit.sql).
        services.AddSingleton<ApiAuditQueue>();
        services.AddSingleton<IApiAuditQueue>(sp => sp.GetRequiredService<ApiAuditQueue>());
        services.AddScoped<IApiAuditRepository, ApiAuditRepository>();
        if (AuditSettings.Enabled(configuration))
            services.AddHostedService<ApiAuditWriterService>();
        services.AddHostedService<BookingHoldExpiryService>();
        if (ApiSettings.RequestTimeoutSeconds(configuration) is not (> 0 and <= 3600)
            || ApiSettings.PaymentRequestTimeoutSeconds(configuration) is not (> 0 and <= 3600))
            throw new InvalidOperationException("ApiSettings:RequestTimeoutSeconds and ApiSettings:PaymentRequestTimeoutSeconds must be between 1 and 3600.");
        services.AddOptions<AuthenticationOptions>()
            .Bind(configuration.GetSection("Authentication"))
            .Validate(options => options.JwtSigningKey.Length >= 32, "Authentication:JwtSigningKey must contain at least 32 characters.")
            .Validate(options => !string.IsNullOrWhiteSpace(options.JwtIssuer), "Authentication:JwtIssuer is required.")
            .Validate(options => !string.IsNullOrWhiteSpace(options.JwtAudience), "Authentication:JwtAudience is required.")
            .ValidateOnStart();

        return services;
    }
}