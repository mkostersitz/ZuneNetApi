using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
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

        builder.Services.AddControllers();
        builder.Services.AddSingleton<LocalTokenService>();

        var app = builder.Build();

        // `dotnet Zune.Net.Login.dll account ...` manages local sign-in accounts
        // instead of starting the web server.
        if (args.Length > 0 && args[0] == "account")
            return await AccountCommand.RunAsync(app.Services, args[1..]);

        // Configure the HTTP request pipeline.

        app.UseWlidAuthorization();

        app.MapControllers();
        app.MapHomeRoute();

        await app.RunAsync();
        return 0;
    }
}
