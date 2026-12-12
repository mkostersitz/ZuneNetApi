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

        // `dotnet Zune.Net.Login.dll account ...` manages local sign-in accounts
        // instead of starting the web server.
        if (args.Length > 0 && args[0] == "account")
            return await AccountCommand.RunAsync(app.Services, args[1..]);

        // Sign-in session keys are encrypted in MongoDB when ZuneNetContext__DataKey is set.
        // Encrypt any stored before it was.
        {
            var db = app.Services.GetRequiredService<Zune.DB.ZuneNetContext>();
            var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
            if (db.EncryptsSecrets)
            {
                int migrated = await db.ProtectStoredSessionKeysAsync();
                log.LogInformation("Session keys are stored encrypted ({Count} existing ones encrypted now)", migrated);
            }
            else
            {
                log.LogWarning("ZuneNetContext__DataKey is not set: sign-in session keys are stored unencrypted");
            }
        }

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
}
