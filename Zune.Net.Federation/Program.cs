using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Zune.Net;
using Zune.Net.Federation;
using Zune.Net.Federation.OneDrive;
using Zune.Net.Federation.Providers;

// Linked Accounts: a web page on the Zune server where each Zune account links the
// streaming and cloud services it already uses (phase 0 of the streaming-sources spec).
var builder = WebApplication.CreateBuilder(args);

builder.Host.ConfigureZuneDB();
builder.Services.Configure<FederationOptions>(builder.Configuration.GetSection("Federation"));

builder.Services.AddSingleton<FederationStore>();
builder.Services.AddSingleton<AppleMusicTokens>();
builder.Services.AddHttpClient<OAuthClient>(c =>
{
    c.Timeout = TimeSpan.FromSeconds(20);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("ZuneServer-LinkedAccounts/1.0");
});
builder.Services.AddTransient<LinkService>();
builder.Services.AddHostedService<TokenRefreshService>();

// Phase 1: index linked OneDrives (music, pictures, videos) for the other Zune services.
builder.Services.AddSingleton<OneDriveStore>();
builder.Services.AddSingleton<MusicBrainzMatcher>();
builder.Services.AddTransient<OneDriveIndexer>();
builder.Services.AddSingleton<OneDriveIndexService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<OneDriveIndexService>());

string? keysDirectory = builder.Configuration["Federation:KeysDirectory"];
var dataProtection = builder.Services.AddDataProtection().SetApplicationName("Zune.Net.Federation");
if (!string.IsNullOrWhiteSpace(keysDirectory))
{
    try
    {
        Directory.CreateDirectory(keysDirectory);
        dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysDirectory));
    }
    catch (UnauthorizedAccessException)
    {
        // Keys stay in memory: people sign in again after a restart.
    }
}

builder.Services.AddAntiforgery(o =>
{
    o.HeaderName = "X-CSRF-TOKEN";
    o.Cookie.Name = "zune_linked_csrf";
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
});
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath = "/signin";
        o.Cookie.Name = "zune_linked";
        o.Cookie.HttpOnly = true;
        // Lax: the provider's redirect back to /link/{service}/callback is a top-level
        // navigation from another site and must still carry the session.
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        o.ExpireTimeSpan = TimeSpan.FromHours(12);
        o.SlidingExpiration = true;
    });
builder.Services.AddAuthorization();

// Behind traefik/nginx: trust X-Forwarded-Proto/Host so redirect URIs use the outside address.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    o.KnownNetworks.Clear();
    o.KnownProxies.Clear();
});

var app = builder.Build();

// MusicBrainz lookups for OneDrive songs share the other services' client settings and cache.
Zune.Net.Helpers.MusicBrainz.Initialize(app.Environment);

try
{
    await app.Services.GetRequiredService<FederationStore>().EnsureIndexesAsync();
    await app.Services.GetRequiredService<OneDriveStore>().EnsureIndexesAsync();
}
catch (Exception ex) when (ex is MongoDB.Driver.MongoException or TimeoutException)
{
    app.Logger.LogWarning(ex, "Couldn't create Linked Accounts indexes (MongoDB unavailable); continuing");
}

app.UseForwardedHeaders();
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "same-origin";
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    await next();
});
app.UseAuthentication();
app.UseAuthorization();

app.MapFederation();

app.Run();

public partial class Program;
