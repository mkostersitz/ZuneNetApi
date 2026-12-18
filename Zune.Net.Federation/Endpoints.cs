using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using Zune.DB;
using Zune.DB.Models;
using Zune.Net.Federation.OneDrive;
using Zune.Net.Federation.Pages;
using Zune.Net.Federation.Providers;
using static Zune.Net.Federation.Pages.Html;

namespace Zune.Net.Federation;

public static partial class Endpoints
{
    const string MemberClaim = "zune:member";

    public static void MapFederation(this WebApplication app)
    {
        app.MapGet("/healthz", () => Results.Text("ok"));

        app.MapGet("/signin", SignInPage).AllowAnonymous();
        app.MapPost("/signin", SignIn).AllowAnonymous();
        app.MapPost("/signout", SignOut);

        app.MapGet("/", Home).RequireAuthorization();
        app.MapGet("/setup", Setup).RequireAuthorization();

        app.MapPost("/link/{service}/start", StartLink).RequireAuthorization();
        app.MapGet("/link/{service}/callback", Callback).RequireAuthorization();
        app.MapPost("/link/{service}/test", TestLink).RequireAuthorization();
        app.MapPost("/link/{service}/unlink", Unlink).RequireAuthorization();
        app.MapPost("/link/onedrive/folder", SetOneDriveFolder).RequireAuthorization();
        app.MapPost("/link/onedrive/scan", ScanOneDrive).RequireAuthorization();
        app.MapGet("/link/applemusic", AppleMusicPage).RequireAuthorization();
        app.MapPost("/link/applemusic/token", AppleMusicToken).RequireAuthorization();

        app.MapPost("/subscriptions", SaveSubscriptions).RequireAuthorization();
        app.MapPost("/purchases/test", AddTestPurchase).RequireAuthorization();
        app.MapPost("/purchases/{id:guid}/{action:regex(^(bought|cancel)$)}", ResolvePurchase).RequireAuthorization();

        MapApi(app);
    }

    // ---- Helpers ----

    record CurrentUser(string UserName, Guid MemberId);

    static CurrentUser User(HttpContext ctx) => new(
        ctx.User.Identity!.Name!,
        Guid.TryParse(ctx.User.FindFirstValue(MemberClaim), out var id) ? id : Guid.Empty);

    static string BaseUrl(HttpContext ctx, FederationOptions options) =>
        !string.IsNullOrWhiteSpace(options.PublicBaseUrl)
            ? options.PublicBaseUrl.TrimEnd('/')
            : $"{ctx.Request.Scheme}://{ctx.Request.Host}{ctx.Request.PathBase}";

    static async Task<bool> CsrfOk(HttpContext ctx, IAntiforgery antiforgery)
    {
        try
        {
            await antiforgery.ValidateRequestAsync(ctx);
            return true;
        }
        catch (AntiforgeryValidationException)
        {
            return false;
        }
    }

    static IResult HtmlResult(string html, int status = 200) =>
        Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, status);

    static IResult Back(string notice, string? service = null, string? detail = null)
    {
        var q = new Dictionary<string, string?> { ["notice"] = notice, ["service"] = service, ["detail"] = detail };
        return Results.Redirect(Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString("/", q.Where(kv => kv.Value != null)!));
    }

    /// <summary>Fixed notice texts, so nothing from the query string is echoed except known names and OAuth codes.</summary>
    static (string? Text, bool Error) NoticeText(HttpRequest req)
    {
        string? service = req.Query["service"];
        string name = service != null ? ProviderCatalog.NameOf(service) : "The service";
        if (service != null && name == service)
            name = "The service";
        string? detail = req.Query["detail"];
        if (detail != null && !OAuthCode().IsMatch(detail))
            detail = null;
        return req.Query["notice"].ToString() switch
        {
            "linked" => ($"{name} is linked.", false),
            "unlinked" => ($"{name} is unlinked and its tokens are deleted.", false),
            "unlinked-revoked" => ($"{name} is unlinked; the provider revoked the token and it is deleted here.", false),
            "tested" => ($"{name} tested. The result is in the table.", false),
            "folder" => ("Folders saved. OneDrive is being indexed again; press Test to check the music folder.", false),
            "scan" => ("OneDrive scan started. Counts update when it finishes; reload in a minute.", false),
            "bad-folder" => ("That folder path isn't valid. Use a path like Music or Media/Music.", true),
            "subscriptions" => ("Your subscriptions are saved.", false),
            "purchase-added" => ("Test purchase added below. Open the store, then mark it bought or cancel it.", false),
            "purchase-bought" => ("Marked as bought.", false),
            "purchase-cancel" => ("Purchase cancelled.", false),
            "not-configured" => ($"{name} isn't set up on this server yet. See Setup.", true),
            "no-key" => ("This server has no ZUNE_DATA_KEY, so it can't store tokens encrypted. Linking is off.", true),
            "denied" => ($"{name} sign-in was cancelled{(detail != null ? $" ({detail})" : "")}.", true),
            "failed" => ($"Linking {name} failed{(detail != null ? $" ({detail})" : "")}. Check the redirect URI on the Setup page.", true),
            "bad-request" => ("That form expired. Try again.", true),
            _ => (null, false),
        };
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,64}$")]
    private static partial Regex OAuthCode();

    // ---- Sign in with the Zune account ----

    static IResult SignInPage(HttpContext ctx, IAntiforgery antiforgery, string? error)
    {
        var tokens = antiforgery.GetAndStoreTokens(ctx);
        string body = $"""
            <h1>sign in</h1>
            <p class="lead">Use the same sign-in name (or your Zune tag) and password you use in the Zune software.</p>
            {Notice(error == "1" ? "That name and password don't match a Zune account on this server." : null, true)}
            <form method="post" action="/signin" class="card">
              {Csrf(tokens.FormFieldName, tokens.RequestToken!)}
              <label>Sign-in name or Zune tag<input type="text" name="userName" autocomplete="username" required autofocus></label>
              <label>Password<input type="password" name="password" autocomplete="current-password" required></label>
              <button>Sign in</button>
            </form>
            """;
        return HtmlResult(Page("Sign in", body));
    }

    static async Task<IResult> SignIn(HttpContext ctx, IAntiforgery antiforgery, ZuneNetContext db)
    {
        if (!await CsrfOk(ctx, antiforgery))
            return Results.Redirect("/signin");
        var form = await ctx.Request.ReadFormAsync();
        string userName = ZuneNetContext.NormalizeUserName(form["userName"].ToString());
        string password = form["password"].ToString();

        var account = userName.Length > 0 ? await db.GetLocalAccountAsync(userName) : null;
        if (account == null && userName.Length > 0 && !userName.Contains('@'))
        {
            // People often type their Zune tag rather than the sign-in name.
            if (await db.GetByZuneTagIgnoreCase(userName) is { UserName: { Length: > 0 } tagOwner })
            {
                userName = ZuneNetContext.NormalizeUserName(tagOwner);
                account = await db.GetLocalAccountAsync(userName);
            }
        }
        if (account == null || password.Length == 0 || !PasswordHasher.Verify(account, password))
        {
            await Task.Delay(Random.Shared.Next(400, 900));
            return Results.Redirect("/signin?error=1");
        }

        var member = await db.GetAsync(Member.GetGuidFromUserName(userName))
            ?? await db.GetSingleAsync(m => m.UserName == userName);
        var identity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.Name, userName),
            new Claim(MemberClaim, (member?.Id ?? Member.GetGuidFromUserName(userName)).ToString()),
        }, CookieAuthenticationDefaults.AuthenticationScheme);
        await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
        return Results.Redirect("/");
    }

    static async Task<IResult> SignOut(HttpContext ctx, IAntiforgery antiforgery)
    {
        if (await CsrfOk(ctx, antiforgery))
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.Redirect("/signin");
    }

    // ---- The Linked Accounts page ----

    static async Task<IResult> Home(HttpContext ctx, IAntiforgery antiforgery, FederationStore store,
        OAuthClient oauth, AppleMusicTokens apple, OneDriveStore oneDrive, OneDriveIndexService scans)
    {
        var user = User(ctx);
        var tokens = antiforgery.GetAndStoreTokens(ctx);
        string csrf = Csrf(tokens.FormFieldName, tokens.RequestToken!);
        var links = (await store.ListLinksAsync(user.UserName)).ToDictionary(l => l.Service);
        var subscriptions = await store.GetSubscriptionsAsync(user.UserName);
        var purchases = await store.ListPurchasesAsync(user.UserName);
        string oneDriveIndex = links.ContainsKey(OneDriveIndexer.Service)
            ? await OneDriveIndexSummary(oneDrive, user.UserName, scans.IsQueued(user.UserName))
            : "";
        var (notice, isError) = NoticeText(ctx.Request);

        var sb = new StringBuilder();
        sb.Append("<h1>linked accounts</h1>");
        sb.Append("<p class=\"lead\">Services you already use, brought into Zune. Tokens are stored encrypted on this server and never shared with the Zune software.</p>");
        sb.Append(Notice(notice, isError));
        if (!store.CanStoreTokens)
            sb.Append(Notice("This server has no ZUNE_DATA_KEY, so linking is off. Set it in .env and restart.", true));

        sb.Append("<h2>sign-in services</h2><div class=\"services\">");
        foreach (var provider in ProviderCatalog.OAuth)
            sb.Append(ServiceRow(provider.Key, provider.Name, provider.Media, provider.Notes,
                links.GetValueOrDefault(provider.Key), oauth.ClientFor(provider) != null, store.CanStoreTokens,
                provider.ManageAccessUrl, csrf, $"/link/{provider.Key}/start", startIsPost: true,
                provider.Key == OneDriveIndexer.Service ? oneDriveIndex : null));
        sb.Append(ServiceRow(ProviderCatalog.AppleMusicKey, "Apple Music", "Music, Music Videos",
            "Needs an Apple Developer Program membership on the server operator. Full songs only play in Apple's player.",
            links.GetValueOrDefault(ProviderCatalog.AppleMusicKey), apple.IsConfigured, store.CanStoreTokens,
            AppleMusicTokens.ManageAccessUrl, csrf, "/link/applemusic", startIsPost: false));
        sb.Append("</div>");

        sb.Append("<h2>subscriptions without sign-in</h2>");
        sb.Append("<p class=\"quiet\">These services offer no sign-in for outside apps. Tick the ones you have; Zune uses them for \"where to watch\" and filters.</p>");
        sb.Append($"<form method=\"post\" action=\"/subscriptions\">{csrf}<div class=\"grid\">");
        foreach (var s in ProviderCatalog.Subscriptions)
        {
            string check = subscriptions.Contains(s.Key) ? " checked" : "";
            sb.Append($"<label class=\"check\"><input type=\"checkbox\" name=\"service\" value=\"{E(s.Key)}\"{check}> <strong>{E(s.Name)}</strong> <small>{E(s.Media)}</small><br><small>{E(s.Notes)}</small></label>");
        }
        sb.Append("</div><p><button>Save subscriptions</button></p></form>");

        sb.Append("<h2>pending purchases</h2>");
        sb.Append("<p class=\"quiet\">Purchases started in Zune for a linked service are finished on that service's own site. Open the store, buy there, then come back and mark it.</p>");
        if (purchases.Count == 0)
            sb.Append("<p class=\"quiet\">Nothing waiting.</p>");
        else
        {
            sb.Append("<table><tr><th>Title</th><th>Service</th><th>Offer</th><th>Status</th><th></th></tr>");
            foreach (var p in purchases)
            {
                sb.Append($"<tr><td>{E(p.Title)}<br><small>{E(p.MediaType)} · added {When(p.Created)} · {E(p.Source)}</small></td>");
                sb.Append($"<td>{E(ProviderCatalog.NameOf(p.Service))}</td><td>{E(p.Offer)} {E(p.PriceText)}</td><td>{E(p.Status)}</td><td class=\"actions\">");
                if (p.Status == PurchaseStatus.Pending)
                {
                    sb.Append($"<a class=\"button\" href=\"{E(p.StoreUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\">Open store</a>");
                    sb.Append($"<form method=\"post\" action=\"/purchases/{p.Id}/bought\" class=\"inline\">{csrf}<button class=\"secondary\">I bought it</button></form>");
                    sb.Append($"<form method=\"post\" action=\"/purchases/{p.Id}/cancel\" class=\"inline\">{csrf}<button class=\"secondary\">Cancel</button></form>");
                }
                sb.Append("</td></tr>");
            }
            sb.Append("</table>");
        }

        sb.Append("<details><summary class=\"quiet\">Add a test purchase</summary>");
        sb.Append($"<form method=\"post\" action=\"/purchases/test\">{csrf}<div class=\"grid\">");
        sb.Append("<label>Title<input name=\"title\" required value=\"Test movie\"></label>");
        sb.Append("<label>Service<select name=\"service\">");
        foreach (var key in new[] { "primevideo", "appletv", "youtube", "applemusic", "amazonmusic", "moviesanywhere" })
            sb.Append($"<option value=\"{key}\">{E(ProviderCatalog.NameOf(key))}</option>");
        sb.Append("</select></label>");
        sb.Append("<label>Store page URL<input name=\"storeUrl\" type=\"url\" required placeholder=\"https://...\"></label>");
        sb.Append("<label>Offer<select name=\"offer\"><option>buy</option><option>rent</option></select></label>");
        sb.Append("</div><p><button class=\"secondary\">Add test purchase</button></p></form></details>");

        return HtmlResult(Page("Linked accounts", sb.ToString(), user.UserName, tokens.FormFieldName, tokens.RequestToken));
    }

    static async Task<string> OneDriveIndexSummary(OneDriveStore oneDrive, string userName, bool queued)
    {
        var states = await oneDrive.ListStatesAsync(userName);
        long songs = await oneDrive.CountAsync(userName, OneDriveKind.Music);
        long identified = await oneDrive.CountMatchedAsync(userName);
        long drm = await oneDrive.CountProtectedAsync(userName);
        long photos = await oneDrive.CountAsync(userName, OneDriveKind.Photo);
        long videos = await oneDrive.CountAsync(userName, OneDriveKind.Video);
        var sb = new StringBuilder("<small>");
        if (states.Count == 0)
            sb.Append(queued ? "Indexing your OneDrive..." : "Not indexed yet. Press Scan now.");
        else
        {
            sb.Append($"Indexed: {songs} song(s), {identified} identified on MusicBrainz");
            if (drm > 0)
                sb.Append($", {drm} DRM-protected (skipped)");
            sb.Append($"; {photos} picture(s); {videos} video(s).");
            var last = states.Max(s => s.LastScan);
            sb.Append($"<br>Last scan {When(last)}{(queued ? "; another scan is queued" : "")}.");
            foreach (var state in states.Where(s => s.LastError != null))
                sb.Append($"<br>{E(state.Kind)}: {E(state.LastError)}");
            foreach (var state in states.Where(s => s.FolderName == null && s.LastError == null))
                sb.Append($"<br>No {(state.Kind switch { OneDriveKind.Music => "Music", OneDriveKind.Photo => "Pictures", _ => "Videos" })} folder found.");
        }
        return sb.Append("</small>").ToString();
    }

    /// <summary>
    /// One service as a card: name and buttons on top, then the account and the last test
    /// side by side, then (OneDrive) the folders form and the index status.
    /// </summary>
    static string ServiceRow(string key, string name, string media, string? notes, LinkedAccount? link,
        bool configured, bool canStore, string manageUrl, string csrf, string startUrl, bool startIsPost,
        string? extraStatus = null)
    {
        var sb = new StringBuilder();
        sb.Append($"<section class=\"service{(link != null ? " linked" : "")}\">");

        // Header: name and what it brings on the left, status and buttons on the right.
        sb.Append($"<div class=\"service-head\"><div><strong class=\"service-name\">{E(name)}</strong> <span class=\"quiet\">{E(media)}</span>");
        if (link != null)
        {
            string label = link.Status == LinkStatus.Linked ? "Linked" : "Link again";
            sb.Append($" <span class=\"badge status-{E(link.Status)}\">{label}</span>");
        }
        else
            sb.Append(configured ? " <span class=\"badge status-off\">Not linked</span>" : " <span class=\"badge status-off\">Not set up on this server</span>");
        sb.Append("</div><div class=\"actions\">");
        bool canLink = configured && canStore;
        string linkLabel = link == null ? "Link" : "Relink";
        if (startIsPost)
            sb.Append($"<form method=\"post\" action=\"{E(startUrl)}\" class=\"inline\">{csrf}<button{(canLink ? "" : " disabled")}>{linkLabel}</button></form>");
        else if (canLink)
            sb.Append($"<a class=\"button\" href=\"{E(startUrl)}\">{linkLabel}</a>");
        else
            sb.Append($"<button disabled>{linkLabel}</button>");
        if (link != null)
        {
            sb.Append($"<form method=\"post\" action=\"/link/{E(key)}/test\" class=\"inline\">{csrf}<button class=\"secondary\">Test</button></form>");
            sb.Append($"<form method=\"post\" action=\"/link/{E(key)}/unlink\" class=\"inline\">{csrf}<button class=\"secondary\">Unlink</button></form>");
        }
        sb.Append("</div></div>");

        if (notes != null)
            sb.Append($"<p class=\"notes\">{E(notes)}</p>");

        if (link != null)
        {
            sb.Append("<div class=\"service-body\"><div><h3>Account</h3>");
            sb.Append($"<p>Linked as {E(link.DisplayName ?? link.ExternalUserId ?? "unknown")}<br><small>since {When(link.LinkedAt)}");
            if (link.ExpiresAt != null)
                sb.Append($" · token until {When(link.ExpiresAt)}");
            sb.Append($"</small><br><a class=\"quiet\" href=\"{E(manageUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\">Manage access at {E(name)}</a></p></div>");
            sb.Append("<div><h3>Last test</h3><p>");
            sb.Append(link.LastTestResult != null
                ? $"{E(link.LastTestResult)}<br><small>{When(link.LastTestAt)}</small>"
                : "<small>Not tested yet.</small>");
            sb.Append("</p></div></div>");

            if (key == "onedrive")
            {
                string folder = link.Options.GetValueOrDefault(LinkService.MusicFolderOption, "");
                string photos = link.Options.GetValueOrDefault(OneDriveIndexer.PhotosFolderOption, "");
                string videos = link.Options.GetValueOrDefault(OneDriveIndexer.VideosFolderOption, "");
                sb.Append("<div class=\"service-body\"><div><h3>Folders</h3>");
                sb.Append($"<form method=\"post\" action=\"/link/onedrive/folder\" class=\"folders\">{csrf}");
                sb.Append($"<label>Music<input name=\"folder\" value=\"{E(folder)}\" placeholder=\"OneDrive's Music folder\"></label>");
                sb.Append($"<label>Pictures<input name=\"photosFolder\" value=\"{E(photos)}\" placeholder=\"OneDrive's Pictures folder\"></label>");
                sb.Append($"<label>Videos<input name=\"videosFolder\" value=\"{E(videos)}\" placeholder=\"{OneDriveIndexer.DefaultVideosFolder}\"></label>");
                sb.Append("<div><button class=\"secondary\">Save folders</button></div></form></div>");
                sb.Append("<div><h3>Index</h3><p>");
                if (!string.IsNullOrEmpty(extraStatus))
                    sb.Append(extraStatus);
                sb.Append($"</p><form method=\"post\" action=\"/link/onedrive/scan\" class=\"inline\">{csrf}<button class=\"secondary\">Scan now</button></form></div></div>");
            }
            else if (!string.IsNullOrEmpty(extraStatus))
                sb.Append($"<p>{extraStatus}</p>");
        }
        sb.Append("</section>");
        return sb.ToString();
    }

    // ---- Linking ----

    static async Task<IResult> StartLink(string service, HttpContext ctx, IAntiforgery antiforgery,
        FederationStore store, OAuthClient oauth, LinkService links, IOptions<FederationOptions> options)
    {
        if (!await CsrfOk(ctx, antiforgery))
            return Back("bad-request");
        var provider = ProviderCatalog.FindOAuth(service);
        if (provider == null)
            return Results.NotFound();
        if (oauth.ClientFor(provider) == null)
            return Back("not-configured", provider.Key);
        if (!store.CanStoreTokens)
            return Back("no-key");
        string url = await links.StartAsync(provider, User(ctx).UserName, BaseUrl(ctx, options.Value));
        return Results.Redirect(url);
    }

    static async Task<IResult> Callback(string service, HttpContext ctx, LinkService links, ILogger<LinkService> log,
        FederationStore store, OneDriveIndexer indexer, OneDriveIndexService scans)
    {
        var provider = ProviderCatalog.FindOAuth(service);
        if (provider == null)
            return Results.NotFound();
        string? error = ctx.Request.Query["error"];
        if (error != null)
            return Back("denied", provider.Key, error);
        string? code = ctx.Request.Query["code"];
        string? state = ctx.Request.Query["state"];
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(state))
            return Back("failed", provider.Key, "missing_code");

        var user = User(ctx);
        try
        {
            var before = await store.GetLinkAsync(user.UserName, provider.Key);
            var link = await links.CompleteAsync(provider, user.UserName, user.MemberId, state, code);
            if (provider.Key == OneDriveIndexer.Service)
            {
                // Another Microsoft account's files must not stay listed under this Zune account.
                if (before != null && before.ExternalUserId != link.ExternalUserId)
                    await indexer.ForgetAsync(user.UserName);
                scans.Request(user.UserName);
            }
            return Back("linked", provider.Key);
        }
        catch (OAuthException ex)
        {
            log.LogWarning("Linking {Service} for {User} failed: {Message}", provider.Key, user.UserName, ex.Message);
            return Back("failed", provider.Key, ex.Error);
        }
        catch (HttpRequestException ex)
        {
            log.LogWarning(ex, "Linking {Service} for {User} failed", provider.Key, user.UserName);
            return Back("failed", provider.Key, "network_error");
        }
    }

    static bool KnownLinkable(string service) =>
        ProviderCatalog.FindOAuth(service) != null || service == ProviderCatalog.AppleMusicKey;

    static async Task<IResult> TestLink(string service, HttpContext ctx, IAntiforgery antiforgery, LinkService links)
    {
        if (!await CsrfOk(ctx, antiforgery))
            return Back("bad-request");
        if (!KnownLinkable(service))
            return Results.NotFound();
        await links.TestAsync(User(ctx).UserName, service);
        return Back("tested", service);
    }

    static async Task<IResult> SetOneDriveFolder(HttpContext ctx, IAntiforgery antiforgery, FederationStore store,
        OneDriveIndexService scans)
    {
        if (!await CsrfOk(ctx, antiforgery))
            return Back("bad-request");
        var form = await ctx.Request.ReadFormAsync();
        var folders = new Dictionary<string, string>();
        foreach (var (field, option) in new[] { ("folder", LinkService.MusicFolderOption),
            ("photosFolder", OneDriveIndexer.PhotosFolderOption), ("videosFolder", OneDriveIndexer.VideosFolderOption) })
        {
            if (!form.ContainsKey(field))
                continue;
            string? folder = LinkService.NormalizeFolderPath(form[field]);
            if (folder == null)
                return Back("bad-folder");
            folders[option] = folder;
        }
        string userName = User(ctx).UserName;
        foreach (var (option, folder) in folders)
            await store.SetOptionAsync(userName, OneDriveIndexer.Service, option, folder);
        scans.Request(userName);
        return Back("folder");
    }

    static async Task<IResult> ScanOneDrive(HttpContext ctx, IAntiforgery antiforgery, OneDriveIndexService scans)
    {
        if (!await CsrfOk(ctx, antiforgery))
            return Back("bad-request");
        scans.Request(User(ctx).UserName);
        return Back("scan");
    }

    static async Task<IResult> Unlink(string service, HttpContext ctx, IAntiforgery antiforgery, LinkService links,
        OneDriveIndexer indexer)
    {
        if (!await CsrfOk(ctx, antiforgery))
            return Back("bad-request");
        if (!KnownLinkable(service))
            return Results.NotFound();
        bool revoked = await links.UnlinkAsync(User(ctx).UserName, service);
        if (service == OneDriveIndexer.Service)
            await indexer.ForgetAsync(User(ctx).UserName);
        return Back(revoked ? "unlinked-revoked" : "unlinked", service);
    }

    static IResult AppleMusicPage(HttpContext ctx, IAntiforgery antiforgery, AppleMusicTokens apple, FederationStore store)
    {
        if (!apple.IsConfigured)
            return Back("not-configured", ProviderCatalog.AppleMusicKey);
        if (!store.CanStoreTokens)
            return Back("no-key");
        var tokens = antiforgery.GetAndStoreTokens(ctx);
        string developerToken = apple.GetDeveloperToken();
        // JSON-encode values placed in the script; HTML-encode is not enough inside <script>.
        string js = $$"""
            <script>
            const developerToken = {{JsonSerializer.Serialize(developerToken)}};
            const csrf = {{JsonSerializer.Serialize(tokens.RequestToken)}};
            const status = (t) => document.getElementById('status').textContent = t;
            document.addEventListener('musickitloaded', async () => {
              try {
                await MusicKit.configure({ developerToken, app: { name: 'Zune Server', build: '1.0' } });
                document.getElementById('go').disabled = false;
                status('Ready. Press the button and sign in with your Apple Account.');
              } catch (e) { status('MusicKit could not start: ' + e); }
            });
            async function link() {
              try {
                const music = MusicKit.getInstance();
                const userToken = await music.authorize();
                if (!userToken) { status('Apple did not return a token.'); return; }
                const r = await fetch('/link/applemusic/token', { method: 'POST',
                  headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrf },
                  body: JSON.stringify({ musicUserToken: userToken }) });
                if (r.ok) { location.href = '/?notice=linked&service=applemusic'; }
                else { status('The server refused the token (HTTP ' + r.status + ').'); }
              } catch (e) { status('Sign-in did not finish: ' + e); }
            }
            </script>
            <script src="{{AppleMusicTokens.MusicKitScript}}" data-web-components async></script>
            """;
        string body = """
            <h1>link apple music</h1>
            <p class="lead">Apple's own sign-in runs in this page (MusicKit on the Web). The server keeps only the Music User Token it returns.</p>
            <p id="status" class="notice">Loading MusicKit...</p>
            <p><button id="go" onclick="link()" disabled>Sign in with Apple Music</button> <a class="button secondary" href="/">Back</a></p>
            """;
        return HtmlResult(Page("Link Apple Music", body, User(ctx).UserName, tokens.FormFieldName, tokens.RequestToken, js));
    }

    record AppleTokenBody(string? MusicUserToken);

    static async Task<IResult> AppleMusicToken(HttpContext ctx, IAntiforgery antiforgery, AppleMusicTokens apple,
        FederationStore store, LinkService links)
    {
        if (!await CsrfOk(ctx, antiforgery))
            return Results.BadRequest();
        if (!apple.IsConfigured || !store.CanStoreTokens)
            return Results.StatusCode(503);
        var body = await ctx.Request.ReadFromJsonAsync<AppleTokenBody>();
        if (string.IsNullOrWhiteSpace(body?.MusicUserToken) || body.MusicUserToken.Length > 4096)
            return Results.BadRequest();
        var user = User(ctx);
        await links.LinkAppleMusicAsync(user.UserName, user.MemberId, body.MusicUserToken);
        return Results.NoContent();
    }

    // ---- Subscriptions and purchases ----

    static async Task<IResult> SaveSubscriptions(HttpContext ctx, IAntiforgery antiforgery, FederationStore store)
    {
        if (!await CsrfOk(ctx, antiforgery))
            return Back("bad-request");
        var form = await ctx.Request.ReadFormAsync();
        var chosen = form["service"].Where(s => s != null && ProviderCatalog.IsSubscription(s)).Select(s => s!);
        await store.SetSubscriptionsAsync(User(ctx).UserName, chosen);
        return Back("subscriptions");
    }

    static bool IsWebUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp);

    static async Task<IResult> AddTestPurchase(HttpContext ctx, IAntiforgery antiforgery, FederationStore store)
    {
        if (!await CsrfOk(ctx, antiforgery))
            return Back("bad-request");
        var form = await ctx.Request.ReadFormAsync();
        string title = form["title"].ToString().Trim();
        string service = form["service"].ToString();
        string storeUrl = form["storeUrl"].ToString().Trim();
        string offer = form["offer"] == "rent" ? "rent" : "buy";
        if (title.Length is 0 or > 200 || !IsWebUrl(storeUrl) || ProviderCatalog.NameOf(service) == service)
            return Back("bad-request");
        await store.AddPurchaseAsync(new PendingPurchase
        {
            Id = Guid.NewGuid(),
            UserName = User(ctx).UserName,
            Service = service,
            Title = title,
            Offer = offer,
            StoreUrl = storeUrl,
            MediaType = "test",
            Source = "test",
            Created = DateTime.UtcNow,
        });
        return Back("purchase-added");
    }

    static async Task<IResult> ResolvePurchase(Guid id, string action, HttpContext ctx, IAntiforgery antiforgery, FederationStore store)
    {
        if (!await CsrfOk(ctx, antiforgery))
            return Back("bad-request");
        string status = action == "bought" ? PurchaseStatus.Bought : PurchaseStatus.Cancelled;
        await store.ResolvePurchaseAsync(User(ctx).UserName, id, status);
        return Back("purchase-" + action);
    }

    // ---- Setup: what to register with each provider ----

    static IResult Setup(HttpContext ctx, IAntiforgery antiforgery, FederationStore store, OAuthClient oauth,
        AppleMusicTokens apple, IOptions<FederationOptions> options)
    {
        var tokens = antiforgery.GetAndStoreTokens(ctx);
        string baseUrl = BaseUrl(ctx, options.Value);
        bool fromRequest = string.IsNullOrWhiteSpace(options.Value.PublicBaseUrl);
        var sb = new StringBuilder();
        sb.Append("<h1>setup</h1><p class=\"lead\">Register an app with each provider you want, using the redirect URI shown, then put its client ID and secret in the server's .env.</p>");
        sb.Append($"<table><tr><th>Public address</th><td><code>{E(baseUrl)}</code>");
        sb.Append(fromRequest
            ? "<br><small>Taken from this request. Set FEDERATION_PUBLIC_BASE_URL so redirect URIs don't change with the address you browse from.</small>"
            : "<br><small>From FEDERATION_PUBLIC_BASE_URL.</small>");
        if (!baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            sb.Append("<br><small>Not https: Google refuses non-https redirect URIs except localhost, and Spotify and Microsoft only allow http for loopback addresses.</small>");
        sb.Append("</td></tr>");
        sb.Append($"<tr><th>Token encryption</th><td>{(store.CanStoreTokens ? "On (ZUNE_DATA_KEY set)" : "Off: set ZUNE_DATA_KEY, linking is disabled without it")}</td></tr>");
        sb.Append($"<tr><th>Service API</th><td>{(string.IsNullOrEmpty(options.Value.AdminKey) ? "Off (ZUNE_ADMIN_KEY not set)" : "On, for callers with X-Zune-Admin-Key")}</td></tr></table>");

        sb.Append("<h2>providers</h2><table><tr><th>Service</th><th>Redirect URI to register</th><th>.env names</th><th>Status</th></tr>");
        foreach (var p in ProviderCatalog.OAuth)
        {
            string env = p.Key.ToUpperInvariant();
            sb.Append($"<tr><td><a href=\"{E(p.ConsoleUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\">{E(p.Name)}</a></td>");
            sb.Append($"<td><code>{E(LinkService.RedirectUri(baseUrl, p))}</code><br><small>Scopes: {E(oauth.ScopesFor(p))}</small></td>");
            sb.Append($"<td><code>{env}_CLIENT_ID</code><br><code>{env}_CLIENT_SECRET</code></td>");
            sb.Append($"<td>{(oauth.ClientFor(p) != null ? "Configured" : "Not set")}</td></tr>");
        }
        sb.Append($"<tr><td><a href=\"{E(AppleMusicTokens.ConsoleUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\">Apple Music</a></td>");
        sb.Append($"<td>No redirect URI. MusicKit runs on <code>{E(baseUrl)}/link/applemusic</code>; the page must be served over https.</td>");
        sb.Append("<td><code>APPLE_MUSIC_TEAM_ID</code><br><code>APPLE_MUSIC_KEY_ID</code><br><code>APPLE_MUSIC_PRIVATE_KEY</code> (the .p8 text)</td>");
        sb.Append($"<td>{(apple.IsConfigured ? "Configured" : "Not set")}</td></tr></table>");
        return HtmlResult(Page("Setup", sb.ToString(), User(ctx).UserName, tokens.FormFieldName, tokens.RequestToken));
    }

    // ---- API for other Zune services (X-Zune-Admin-Key) ----

    static void MapApi(WebApplication app)
    {
        var api = app.MapGroup("/api").AddEndpointFilter(async (ctx, next) =>
        {
            var options = ctx.HttpContext.RequestServices.GetRequiredService<IOptions<FederationOptions>>().Value;
            string? sent = ctx.HttpContext.Request.Headers["X-Zune-Admin-Key"];
            if (string.IsNullOrEmpty(options.AdminKey) || sent == null
                || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent), Encoding.UTF8.GetBytes(options.AdminKey)))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return await next(ctx);
        });

        // A fresh access token for an adapter (phase 1+). Refreshes first if it is about to expire.
        api.MapGet("/users/{userName}/links/{service}/token", async (string userName, string service, LinkService links) =>
        {
            var link = await links.GetFreshAsync(ZuneNetContext.NormalizeUserName(userName), service);
            return link == null
                ? Results.NotFound()
                : Results.Json(new
                {
                    service = link.Service,
                    access_token = link.AccessToken,
                    expires_at = link.ExpiresAt,
                    external_user_id = link.ExternalUserId,
                    options = link.Options,
                });
        });

        api.MapGet("/users/{userName}/links", async (string userName, FederationStore store) =>
            Results.Json((await store.ListLinksAsync(ZuneNetContext.NormalizeUserName(userName)))
                .Select(l => new { l.Service, l.Status, l.DisplayName, l.ExternalUserId, l.ExpiresAt, l.LinkedAt })));

        // Phase 1: what is indexed from the user's OneDrive.
        api.MapGet("/users/{userName}/onedrive", async (string userName, OneDriveStore oneDrive) =>
        {
            userName = ZuneNetContext.NormalizeUserName(userName);
            var states = await oneDrive.ListStatesAsync(userName);
            return Results.Json(new
            {
                songs = await oneDrive.CountAsync(userName, OneDriveKind.Music),
                identified = await oneDrive.CountMatchedAsync(userName),
                protectedSongs = await oneDrive.CountProtectedAsync(userName),
                photos = await oneDrive.CountAsync(userName, OneDriveKind.Photo),
                videos = await oneDrive.CountAsync(userName, OneDriveKind.Video),
                folders = states.Select(s => new { s.Kind, s.FolderName, s.Count, s.LastScan, s.LastError }),
            });
        });

        // A fresh, short-lived download URL for an indexed OneDrive file. Catalog streams songs
        // from it over plain http, since the Zune software won't fetch https media.
        api.MapGet("/users/{userName}/onedrive/items/{itemId}/download", async (string userName, string itemId,
            OneDriveStore oneDrive, OneDriveIndexer indexer, CancellationToken ct) =>
        {
            userName = ZuneNetContext.NormalizeUserName(userName);
            var item = await oneDrive.GetItemAsync(userName, itemId);
            if (item == null || item.Kind == OneDriveKind.Folder || item.Protected)
                return Results.NotFound();
            try
            {
                string? url = await indexer.GetDownloadUrlAsync(userName, itemId, ct);
                return url == null
                    ? Results.NotFound()
                    : Results.Json(new { url, name = item.Name, size = item.Size, mimeType = item.MimeType });
            }
            catch (Exception ex) when (ex is HttpRequestException or GraphException or OAuthException)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
            }
        });

        api.MapGet("/users/{userName}/subscriptions", async (string userName, FederationStore store) =>
            Results.Json(await store.GetSubscriptionsAsync(ZuneNetContext.NormalizeUserName(userName))));

        // Commerce calls this when Zune's Buy is pressed on an item from a linked service.
        api.MapPost("/users/{userName}/purchases", async (string userName, NewPurchase body, FederationStore store) =>
        {
            if (string.IsNullOrWhiteSpace(body.Title) || body.Title.Length > 200 || !IsWebUrl(body.StoreUrl)
                || string.IsNullOrWhiteSpace(body.Service) || ProviderCatalog.NameOf(body.Service) == body.Service)
                return Results.BadRequest();
            var purchase = new PendingPurchase
            {
                Id = Guid.NewGuid(),
                UserName = ZuneNetContext.NormalizeUserName(userName),
                Service = body.Service,
                Title = body.Title.Trim(),
                Offer = body.Offer == "rent" ? "rent" : "buy",
                PriceText = body.PriceText,
                StoreUrl = body.StoreUrl!,
                MediaType = body.MediaType,
                Source = body.Source ?? "api",
                Created = DateTime.UtcNow,
            };
            await store.AddPurchaseAsync(purchase);
            return Results.Json(new { id = purchase.Id }, statusCode: StatusCodes.Status201Created);
        });
    }

    public record NewPurchase(string? Service, string? Title, string? StoreUrl, string? Offer, string? PriceText, string? MediaType, string? Source);
}
