using ESPresense.Extensions;
using ESPresense.Models;
using ESPresense.Services;
using MQTTnet.Diagnostics.Logger;
using Serilog;
using Serilog.Events;
using ESPresense.Optimizers;
using ESPresense.Controllers;
using ESPresense.Utils;
using Microsoft.AspNetCore.DataProtection;
using Flurl.Http.Newtonsoft;
using Flurl.Http;
using ModelContextProtocol.Server;

var builder = WebApplication.CreateBuilder(args);

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

FlurlHttp.Clients.UseNewtonsoft();

builder.Host.UseSerilog((context, cfg) => cfg.ReadFrom.Configuration(context.Configuration));

Log.Logger.Information(MathNet.Numerics.Control.Describe().Trim('\r', '\n'));

var configDir = Environment.GetEnvironmentVariable("CONFIG_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".espresense");
var storageDir = Path.Combine(configDir, ".storage");
Directory.CreateDirectory(storageDir);

builder.Services.AddSingleton(a => new ConfigLoader(configDir, a.GetRequiredService<ILogger<ConfigLoader>>()));
builder.Services.AddHostedService(a => a.GetRequiredService<ConfigLoader>());

builder.Services.AddDataProtection()
    .UseEphemeralDataProtectionProvider();

builder.Services.AddSingleton<HttpClient>();
builder.Services.AddSingleton<IMqttNetLogger>(a => new MqttNetLogger(a.GetRequiredService<ILogger<MqttNetLogger>>()));
builder.Services.AddSingleton<MqttCoordinator>();
builder.Services.AddSingleton<IMqttCoordinator>(provider => provider.GetRequiredService<MqttCoordinator>());
builder.Services.AddSingleton<TelemetryService>();
builder.Services.AddSingleton<GlobalEventDispatcher>();
builder.Services.AddSingleton<DeviceTracker>();
builder.Services.AddSingleton<DeviceSensorService>();
builder.Services.AddSingleton<SupervisorConfigLoader>();
builder.Services.AddSingleton(a => new DeviceHistoryStore(storageDir, a.GetRequiredService<ConfigLoader>(), a.GetRequiredService<ILogger<DeviceHistoryStore>>()));
builder.Services.AddSingleton<DeviceSettingsStore>();
builder.Services.AddSingleton<NodeSettingsStore>();
builder.Services.AddSingleton<NodeTelemetryStore>();
builder.Services.AddSingleton<FirmwareTypeStore>();
builder.Services.AddSingleton<IFirmwareTypeStore>(provider => provider.GetRequiredService<FirmwareTypeStore>());
builder.Services.AddSingleton<NodeStateMapper>();
builder.Services.AddSingleton<FirmwareUpdateJobService>();
builder.Services.AddSingleton<FirmwareCatalogService>();
builder.Services.AddSingleton<DeviceService>();
builder.Services.AddSingleton<DeviceCaptureService>();
builder.Services.AddSingleton<IDeviceStatePublisher, DeviceStatePublisher>();
builder.Services.AddSingleton<IDeviceHistoryWriter, DeviceHistoryWriter>();
builder.Services.AddSingleton<LeaseService>();
builder.Services.AddSingleton<ILeaseService>(provider => provider.GetRequiredService<LeaseService>());

// Register retained-message consumers before any hosted publisher opens the MQTT connection.
builder.Services.AddHostedService(provider => provider.GetRequiredService<DeviceSettingsStore>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<NodeSettingsStore>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<NodeTelemetryStore>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<DeviceTracker>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<DeviceSensorService>());
builder.Services.AddHostedService<MultiScenarioLocator>();
// A singleton as well as a hosted service, so OptimizerDebugService reads the same runner's history and last cycle.
builder.Services.AddSingleton<OptimizationRunner>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<OptimizationRunner>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<TelemetryService>());
builder.Services.AddHostedService<DeviceCleanupService>();
builder.Services.AddSingleton<State>();
builder.Services.AddSingleton<CalibrationService>();
builder.Services.AddSingleton(provider => new OptimizerDebugService(provider.GetRequiredService<OptimizationRunner>(), provider.GetRequiredService<State>()));
builder.Services.AddSingleton<DeviceEnricher>();
builder.Services.AddTransient<StateWebSocketSession>();
builder.Services.AddControllersWithViews().AddJsonOptions(opt => JsonDefaults.ConfigureWeb(opt.JsonSerializerOptions));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o => o.SchemaFilter<CalibrationCellSchemaFilter>());
builder.Services.AddHealthChecks();

builder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new ModelContextProtocol.Protocol.Implementation { Name = "ESPresense.Companion", Version = "1.0.0" };
})
    .WithResources<McpResources>()
    .WithTools<McpResources>()
    .WithTools<McpOptimizerTools>()
    .WithTools<McpDeviceTools>()
    .WithHttpTransport();

var app = builder.Build();

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromMinutes(15)
});

app.UseSerilogRequestLogging(o =>
{
    o.EnrichDiagnosticContext = (dc, ctx) => dc.Set("UserAgent", ctx?.Request.Headers.UserAgent);
    o.GetLevel = (ctx, ms, ex) => ex != null ? LogEventLevel.Error : ctx.Response.StatusCode > 499 ? LogEventLevel.Error : ms > 500 ? LogEventLevel.Warning : ctx.Request.Path.Value.IndexOf("/state", StringComparison.OrdinalIgnoreCase) > 0 ? LogEventLevel.Verbose : LogEventLevel.Debug;
});

app.UseSwagger(c => c.RouteTemplate = "api/swagger/{documentName}/swagger.{json|yaml}");
app.UseSwaggerUI(c => c.RoutePrefix = "api/swagger");

// Hashed chunks are cached for good; index.html, version.json and the rest are revalidated on every use, so a
// browser never boots the previous build from its cache after an add-on update (see SpaIndex.CacheControlFor).
var spaFiles = new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = SpaIndex.CacheControlFor(ctx.Context.Request.Path)
};
app.UseStaticFiles(spaFiles);
app.UseRouting();
app.MapMcp("/api/mcp");
app.MapHealthChecks("/healthz");

app.MapControllerRoute(
    name: "default",
    pattern: "{controller}/{action=Index}/{id?}");

// Client-side routes (/devices/{id}, ...) get index.html with its relative paths rebased to the request's depth.
app.MapSpaFallback(SpaIndex.ShellCacheControl);

app.Run();
