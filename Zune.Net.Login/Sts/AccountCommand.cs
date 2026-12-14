using Microsoft.Extensions.DependencyInjection;
using System;
using System.Threading.Tasks;
using Zune.DB;
using Zune.DB.Models;

namespace Zune.Net.Login.Sts
{
    /// <summary>
    /// Command line management of local sign-in accounts, e.g.
    /// <c>docker compose exec login dotnet Zune.Net.Login.dll account add you@example.com YourZuneTag</c>.
    /// The password is read from the ZUNE_PASSWORD environment variable or prompted for,
    /// so it never ends up in shell history.
    /// </summary>
    public static class AccountCommand
    {
        const string Usage =
            "Usage:\n" +
            "  account add <sign-in name> <Zune tag>   create an account (and its Zune member)\n" +
            "  account passwd <sign-in name>           change an account's password\n" +
            "  account list                            list the accounts\n" +
            "Set ZUNE_PASSWORD to pass the password non-interactively.";

        public static async Task<int> RunAsync(IServiceProvider services, string[] args)
        {
            if (args.Length < 1 || (args.Length < 2 && args[0] != "list"))
            {
                Console.Error.WriteLine(Usage);
                return 2;
            }

            var db = services.GetRequiredService<ZuneNetContext>();
            string userName = args.Length > 1 ? ZuneNetContext.NormalizeUserName(args[1]) : string.Empty;

            switch (args[0])
            {
                case "add":
                {
                    if (args.Length < 3)
                    {
                        Console.Error.WriteLine(Usage);
                        return 2;
                    }
                    if (await db.GetLocalAccountAsync(userName) != null)
                    {
                        Console.Error.WriteLine($"Account {userName} already exists. Use 'account passwd' to change its password.");
                        return 1;
                    }

                    string password = ReadPassword();
                    if (LocalAccounts.Validate(userName, args[2], password) is { } problem)
                    {
                        Console.Error.WriteLine(problem);
                        return 1;
                    }
                    await LocalAccounts.CreateAsync(db, userName, args[2], password);
                    Console.WriteLine($"Created account {userName} with Zune tag {args[2]}.");
                    return 0;
                }

                case "passwd":
                {
                    if (await db.GetLocalAccountAsync(userName) == null)
                    {
                        Console.Error.WriteLine($"No account named {userName}.");
                        return 1;
                    }
                    string password = ReadPassword();
                    if (LocalAccounts.Validate(userName, null, password) is { } problem)
                    {
                        Console.Error.WriteLine(problem);
                        return 1;
                    }
                    await LocalAccounts.SetPasswordAsync(db, userName, password);
                    Console.WriteLine($"Password changed for {userName}.");
                    return 0;
                }

                case "list":
                {
                    foreach (var account in await db.ListLocalAccountsAsync())
                        Console.WriteLine(account.UserName);
                    return 0;
                }

                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }

        static string ReadPassword()
        {
            string? fromEnv = Environment.GetEnvironmentVariable("ZUNE_PASSWORD");
            if (!string.IsNullOrEmpty(fromEnv))
                return fromEnv;

            if (Console.IsInputRedirected)
                return Console.ReadLine() ?? throw new InvalidOperationException("No password supplied.");

            Console.Write("Password: ");
            var pw = new System.Text.StringBuilder();
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter) break;
                if (key.Key == ConsoleKey.Backspace) { if (pw.Length > 0) pw.Length--; continue; }
                pw.Append(key.KeyChar);
            }
            Console.WriteLine();
            if (pw.Length == 0)
                throw new InvalidOperationException("The password cannot be empty.");
            return pw.ToString();
        }
    }
}
