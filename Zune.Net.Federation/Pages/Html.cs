using System.Net;
using System.Text;

namespace Zune.Net.Federation.Pages;

/// <summary>Tiny HTML helpers: every page is plain server-rendered HTML, no client framework.</summary>
public static class Html
{
    public static string E(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);

    /// <summary>Hidden antiforgery field for a form.</summary>
    public static string Csrf(string fieldName, string token) =>
        $"<input type=\"hidden\" name=\"{E(fieldName)}\" value=\"{E(token)}\">";

    public static string Page(string title, string body, string? userName = null, string? csrfField = null, string? csrfToken = null, string? head = null)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\">");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append($"<title>{E(title)} · Zune Server</title><style>{Css}</style>{head}</head><body>");
        sb.Append("<header><div class=\"brand\">zune <span>linked accounts</span></div>");
        if (userName != null)
        {
            sb.Append("<nav><a href=\"/\">Accounts</a><a href=\"/setup\">Setup</a>");
            sb.Append($"<form method=\"post\" action=\"/signout\" class=\"inline\">{Csrf(csrfField!, csrfToken!)}<button class=\"link\">Sign out {E(userName)}</button></form></nav>");
        }
        sb.Append("</header><main>").Append(body).Append("</main></body></html>");
        return sb.ToString();
    }

    public static string Notice(string? text, bool error = false) =>
        string.IsNullOrEmpty(text) ? string.Empty : $"<p class=\"notice{(error ? " error" : string.Empty)}\">{E(text)}</p>";

    public static string When(DateTime? utc) =>
        utc is { } t ? t.ToUniversalTime().ToString("yyyy-MM-dd HH:mm") + " UTC" : "";

    const string Css = """
        :root { --accent: #ec008c; --accent2: #f47b20; --ink: #1d1d1f; --quiet: #6b6b70; --rule: #e3e3e6; --bg: #fafafa; }
        * { box-sizing: border-box; }
        body { margin: 0; font: 15px/1.45 "Segoe UI", system-ui, sans-serif; color: var(--ink); background: var(--bg); }
        header { display: flex; justify-content: space-between; align-items: center; padding: 14px 28px; background: #111; color: #fff; }
        .brand { font-size: 26px; font-weight: 300; letter-spacing: -0.5px; text-transform: lowercase; }
        .brand span { font-size: 15px; color: var(--accent); margin-left: 6px; }
        nav { display: flex; gap: 18px; align-items: center; }
        nav a, nav button.link { color: #ddd; text-decoration: none; font-size: 14px; }
        main { max-width: 980px; margin: 0 auto; padding: 24px 28px 60px; }
        h1 { font-weight: 300; font-size: 32px; margin: 8px 0 4px; text-transform: lowercase; }
        h2 { font-weight: 400; font-size: 20px; margin: 32px 0 8px; text-transform: lowercase; color: var(--accent); }
        p.lead { color: var(--quiet); margin-top: 0; }
        table { width: 100%; border-collapse: collapse; background: #fff; border: 1px solid var(--rule); }
        th, td { text-align: left; padding: 10px 12px; border-bottom: 1px solid var(--rule); vertical-align: top; }
        th { font-weight: 600; font-size: 13px; color: var(--quiet); }
        td small, .quiet { color: var(--quiet); font-size: 13px; }
        .status-linked { color: #1a7f37; font-weight: 600; }
        .status-needs-relink { color: #b35900; font-weight: 600; }
        .status-off { color: var(--quiet); }
        form.inline { display: inline; margin: 0; }
        button, .button { font: inherit; font-size: 14px; padding: 6px 14px; border-radius: 3px; border: 1px solid var(--accent); background: var(--accent); color: #fff; cursor: pointer; text-decoration: none; display: inline-block; }
        button.secondary, .button.secondary { background: #fff; color: var(--accent); }
        button.link { border: 0; background: none; padding: 0; cursor: pointer; }
        button:disabled { opacity: 0.4; cursor: default; }
        .actions { display: flex; gap: 8px; flex-wrap: wrap; align-items: center; min-width: 220px; }
        .actions .manage { flex-basis: 100%; }
        tr.has-sub td { border-bottom: 0; padding-bottom: 4px; }
        tr.sub td { padding-top: 0; }
        form.folders { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)) auto; gap: 8px 12px; align-items: end; margin-bottom: 8px; }
        form.folders label { color: var(--quiet); font-size: 13px; }
        form.folders input { display: block; width: 100%; padding: 6px 8px; font: inherit; margin-top: 2px; }
        @media (max-width: 720px) { form.folders { grid-template-columns: 1fr; } }
        .notice { padding: 10px 14px; background: #eef7ee; border-left: 4px solid #1a7f37; }
        .notice.error { background: #fdf0e6; border-left-color: #b35900; }
        label.check { display: block; padding: 8px 0; border-bottom: 1px solid var(--rule); }
        .card { background: #fff; border: 1px solid var(--rule); padding: 20px; max-width: 420px; }
        .card input[type=text], .card input[type=password], .grid input, .grid select { width: 100%; padding: 8px; font: inherit; margin: 4px 0 12px; }
        .grid { display: grid; grid-template-columns: 1fr 1fr; gap: 0 16px; background: #fff; border: 1px solid var(--rule); padding: 16px; }
        code { font-size: 13px; background: #f0f0f2; padding: 1px 4px; word-break: break-all; }
        """;
}
