using System.Text.Json.Serialization;
using ASync.Api.HostedServices;
using ASync.Api.Hubs;
using ASync.Api.Options;
using ASync.Api.Controllers;
using ASync.Api.Services;
using ASync.Api.Services.Alerts;
using ASync.Api.Services.Push;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Infrastructure.Data;
using ASync.Infrastructure.Repositories;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace ASync.Api;

/// <summary>The server's services, in groups. <c>Program.cs</c> adds them in this order.</summary>
public static class ServiceRegistration
{
    /// <summary>PostgreSQL, and the Data Protection key ring in it (sign-in cookies and stored credentials survive restarts).</summary>
    public static IServiceCollection AddDatabase(this IServiceCollection services, string connectionString)
    {
        // Registers IDbContextFactory<AppDbContext> (singleton) and AppDbContext (scoped).
        services.AddDbContextFactory<AppDbContext>(o => o.UseNpgsql(DatabaseConnection.WithDefaults(connectionString)));
        services.AddDataProtection().SetApplicationName("ASync").PersistKeysToDbContext<AppDbContext>();
        return services;
    }

    /// <summary>Accounts, devices, storage back-ends, folders, their data and its maintenance.</summary>
    public static IServiceCollection AddCore(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddMemoryCache();
        services.AddSingleton<ServerLog>(); // the Log page: what every logger writes, the last lines in memory
        services.AddSingleton<ILoggerProvider, ServerLogProvider>();
        services.AddScoped<ServerLogService>();
        services.AddSingleton<PublicUrl>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
        services.AddScoped<IPasswordHasher<AppUser>, PasswordHasher<AppUser>>();
        services.AddScoped<IDeviceRepository, DeviceRepository>();
        services.AddScoped<DeviceProvisioningService>();
        services.AddScoped<IStorageBackendRepository, StorageBackendRepository>();
        services.AddScoped<StorageBackendService>();
        services.AddScoped<IUserAreaRepository, UserAreaRepository>();
        services.AddScoped<UserAreaService>();

        services.AddScoped<IFolderRepository, FolderRepository>();
        services.AddScoped<FolderService>();
        services.AddScoped<FolderMembershipService>();
        services.AddScoped<BackupRepositoryService>();
        services.AddSingleton<FolderLeaseService>();
        services.AddHttpContextAccessor();
        services.AddSingleton<FolderBackendCache>();
        services.AddHostedService<FolderBackendSweeper>();

        services.AddSingleton<SnapshotService>();
        services.AddSingleton<PlainFileService>();
        services.AddSingleton(typeof(DownloadTickets<>));
        services.AddSingleton<UploadTickets>();
        services.AddSingleton<DownloadTickets>();
        services.AddSingleton<ClientRequirements>();
        services.AddSingleton<UploadLimits>();
        services.AddScoped<IUploadSessionRepository, UploadSessionRepository>();
        services.AddScoped<UploadService>();
        services.AddScoped<IFolderChangeRepository, FolderChangeRepository>();
        services.AddScoped<FolderChangeLog>();
        services.AddScoped<IFileHashRepository, FileHashRepository>();
        services.AddScoped<FileHashes>();
        services.AddScoped<FileCheckService>();
        services.AddHostedService<CleanupScheduler>();

        services.AddSingleton<MaintenanceOptions>();
        services.AddSingleton<MaintenanceClaims>();
        services.AddScoped<FolderMaintenanceService>();
        services.AddHostedService<MaintenanceScheduler>();
        return services;
    }

    /// <summary>Storage usage scans, quotas, and back-end health checks.</summary>
    public static IServiceCollection AddUsageAndHealth(this IServiceCollection services)
    {
        services.AddScoped<IUsageRepository, UsageRepository>();
        services.AddSingleton<UsageOptions>();
        services.AddSingleton<UsageScanSignal>();
        services.AddScoped<UsageService>();
        services.AddHostedService<UsageScanner>();
        services.AddSingleton<HealthOptions>();
        services.AddScoped<StorageHealthService>();
        return services.AddHostedService<StorageHealthScheduler>();
    }

    /// <summary>Deleting folders and users and purging their stored data, and converting folders: background jobs.</summary>
    public static IServiceCollection AddPurges(this IServiceCollection services)
    {
        services.AddScoped<IPurgeJobRepository, PurgeJobRepository>();
        services.AddScoped<PurgeService>();
        services.AddScoped<AccountDeletionService>();
        services.AddSingleton<PurgeSignal>();
        services.AddHostedService<PurgeWorker>();
        // Conversions of folders to the open layout or another encryption, also in the background.
        services.AddScoped<ConversionService>();
        services.AddScoped<FolderMoveService>();
        services.AddSingleton<ConversionSignal>();
        return services.AddHostedService<ConversionWorker>();
    }

    /// <summary>
    /// Waking devices (<c>Push__Mode</c>: UnifiedPush by default, Direct for APNs too, or None; see <see cref="PushSettings"/>)
    /// and alerts (overdue detection; webhook, ntfy, e-mail). Alerts need no push: they work from what devices report.
    /// </summary>
    public static IServiceCollection AddPushAndAlerts(this IServiceCollection services, IConfiguration configuration)
    {
        var push = PushSettings.FromConfiguration(configuration);
        services.AddSingleton(push);
        services.AddSingleton<PushQueue>();
        services.AddSingleton<PushThrottle>();
        services.AddScoped<PushService>();
        services.AddHostedService<PushDispatcher>();
        // Device-supplied endpoints: the same stance as alert webhooks (http/https only, no redirects, a short timeout).
        services.AddHttpClient(PushService.HttpClientName, c => c.Timeout = push.Timeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = push.Timeout });
        // APNs: HTTP/2 to Apple; one sender, so its provider token is reused (Apple limits new ones).
        services.AddSingleton<ApnsSender>();
        services.AddHttpClient(ApnsSender.HttpClientName, c => c.Timeout = push.Timeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false, ConnectTimeout = push.Timeout, EnableMultipleHttp2Connections = true,
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10),
            });

        services.AddSingleton(AlertOptions.FromConfiguration(configuration));
        services.AddSingleton(SmtpOptions.FromConfiguration(configuration));
        services.AddSingleton(new ServerStarted(DateTime.UtcNow));
        // User-supplied addresses: short timeout, no redirects (and AlertSender only accepts http/https).
        services.AddHttpClient(AlertSender.HttpClientName, c => c.Timeout = AlertSender.Timeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = AlertSender.Timeout });
        services.AddScoped<IAlertRepository, AlertRepository>();
        services.AddScoped<IAlertSender, AlertSender>();
        services.AddScoped<AlertService>();
        services.AddScoped<AlertMonitor>();
        return services.AddHostedService<AlertScheduler>();
    }

    /// <summary>SignalR (<c>/hubs/sync</c>): events for pages and devices; devices also answer browse and list requests.</summary>
    public static IServiceCollection AddRealtime(this IServiceCollection services)
    {
        services.AddSignalR(o => o.MaximumReceiveMessageSize = BrowseLimits.MaxReplyBytes) // a device's directory listing
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        services.AddSingleton<ISyncNotifier, SyncNotifier>();
        services.AddSingleton<IDeviceLiveness, HubDeviceLiveness>();
        services.AddSingleton<DeviceConnections>();
        services.AddSingleton<IDeviceBrowseChannel, HubDeviceBrowseChannel>();
        services.AddScoped<IDeviceWaker, PushDeviceWaker>();
        services.AddScoped<DeviceBrowseService>();
        services.AddScoped<DeviceLogService>();
        services.AddScoped<DeviceActivityService>();
        return services.AddScoped<DeviceListService>();
    }

    /// <summary>Controllers (enums as strings, as in SignalR), the health check, and forwarded headers behind a reverse proxy.</summary>
    public static IServiceCollection AddApi(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddControllers(o => o.Filters.Add<FolderMovingFilter>()).AddJsonOptions(o =>
        {
            o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
            // Polymorphic DTOs (storage settings) carry a "type" discriminator that need not come first.
            o.JsonSerializerOptions.AllowOutOfOrderMetadataProperties = true;
        });
        services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database");
        // TLS terminated at a proxy: trust X-Forwarded-For/Proto/Host so client IPs and https links are right.
        if (configuration.GetValue<bool>("TrustForwardedHeaders"))
            services.Configure<ForwardedHeadersOptions>(o =>
            {
                o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
                o.KnownIPNetworks.Clear();
                o.KnownProxies.Clear();
            });
        return services;
    }
}
