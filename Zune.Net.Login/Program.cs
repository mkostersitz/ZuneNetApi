using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Threading.Tasks;
using Zune.Net.Login.Sts;
using Zune.Net.Middleware;

namespace Zune.Net.Login;

public class Program
{
    public static async Task<int> Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        // Add services to the container.

        builder.Host.ConfigureZuneDB();

        // Pass-through traffic includes browser sign-in pages whose OAuth URLs and
        // cookies exceed Kestrel's defaults (8 KB request line, 32 KB headers), which
        // Kestrel would reject with 400 before the request is forwarded.
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Limits.MaxRequestLineSize = 64 * 1024;
            o.Limits.MaxRequestHeadersTotalSize = 256 * 1024;
            o.Limits.MaxRequestBufferSize = 1024 * 1024;
        });

        builder.Services.AddControllers();
        builder.Services.AddSingleton<LocalTokenService>();

        var app = builder.Build();

        await ProtectSecretsAsync(app);

        // `dotnet Zune.Net.Login.dll account ...` manages local sign-in accounts
        // instead of starting the web server.
        if (args.Length > 0 && args[0] == "account")
            return await AccountCommand.RunAsync(app.Services, args[1..]);

        // Configure the HTTP request pipeline.

        // The Zune PC sends all of login.live.com here (hosts entry), so anything that
        // isn't the token service (sign-in pages, Windows account endpoints...) is
        // passed through to Microsoft. Zune's own RST2 requests are picked out in
        // RstController.
        app.Use(async (context, next) =>
        {
            string path = context.Request.Path.Value ?? string.Empty;
            bool isLoginLive = string.Equals(context.Request.Host.Host, UpstreamProxy.LOGIN_LIVE_COM, System.StringComparison.OrdinalIgnoreCase);
            bool isTokenService = path.Equals("/RST2.srf", System.StringComparison.OrdinalIgnoreCase)
                || path.Equals("/RST.srf", System.StringComparison.OrdinalIgnoreCase);
            if (isLoginLive && !isTokenService)
            {
                var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Passthrough");
                using var response = await UpstreamProxy.ForwardAsync(context, UpstreamProxy.LOGIN_LIVE_COM, logger);
                return;
            }
            await next();
        });

        // After sign-in Zune's embedded browser (zunehost) opens
        // live.zune.net/{locale}/software/linkCookie.ashx?uid=..., which on Microsoft's side
        // starts a web sign-in. Point live.zune.net here and the step ends locally instead.
        app.Use(async (context, next) =>
        {
            if (string.Equals(context.Request.Host.Host, "live.zune.net", System.StringComparison.OrdinalIgnoreCase))
            {
                bool linkCookie = (context.Request.Path.Value ?? string.Empty)
                    .EndsWith("/software/linkCookie.ashx", System.StringComparison.OrdinalIgnoreCase);
                context.Response.StatusCode = linkCookie ? 200 : 404;
                if (linkCookie)
                {
                    context.Response.ContentType = "text/html; charset=utf-8";
                    await context.Response.WriteAsync("<html><body></body></html>");
                }
                return;
            }
            await next();
        });

        app.UseWlidAuthorization();

        app.MapControllers();
        app.MapHomeRoute();

        await app.RunAsync();
        return 0;
    }

    /// <summary>
    /// With a data key (ZUNE_DATA_KEY), encrypts any password hashes, salts and DA session
    /// keys still stored in plaintext. Without one, refuses to start if secrets are already
    /// encrypted, since every sign-in would fail.
    /// </summary>
    static async Task ProtectSecretsAsync(WebApplication app)
    {
        var db = app.Services.GetRequiredService<Zune.DB.ZuneNetContext>();
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("DataProtection");
        try
        {
            if (db.EncryptsSecrets)
            {
                var (accounts, tokens) = await db.EncryptLegacySecretsAsync();
                log.LogInformation("Sign-in secrets are encrypted at rest (encrypted {Accounts} legacy account(s) and {Tokens} token(s) now)", accounts, tokens);
            }
            else if (await db.CountEncryptedSecretsAsync() > 0)
            {
                throw new Zune.DB.ZuneNetConfigurationException(
                    "Sign-in secrets in MongoDB are encrypted, but no key is configured. Set ZUNE_DATA_KEY in .env to the key they were encrypted with.");
            }
            else
            {
                log.LogWarning("ZUNE_DATA_KEY is not set: password hashes and session keys are stored unencrypted in MongoDB");
            }
        }
        catch (System.Exception ex) when (ex is MongoDB.Driver.MongoException or System.TimeoutException)
        {
            log.LogWarning(ex, "Couldn't check sign-in secret encryption (MongoDB unavailable); continuing");
        }
    }
}
