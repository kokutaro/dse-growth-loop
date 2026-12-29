using System.Net;

namespace Dse.Api;

// Only used by the loopback demo behind Tailscale Serve. The local demo account
// switcher is not authentication, so check Serve's identity before even serving HTML.
public static class TailnetPreview
{
    public static void Configure(WebApplication app, bool demo)
    {
        var host = app.Configuration["TailnetPreview:Host"];
        var login = app.Configuration["TailnetPreview:Login"];
        if (host is null && login is null) return;
        if (!demo || string.IsNullOrWhiteSpace(login) || string.IsNullOrWhiteSpace(host) ||
            Uri.CheckHostName(host) != UriHostNameType.Dns || !host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Tailscale での確認にはローカルの Demo と接続先、利用者の指定が必要です。");

        var authority = app.Configuration["Data:EngineeringOnly"] == "true" ? host + ":9444" : host;
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            if (!Allows(context, authority, login))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            foreach (var header in new[] { "Tailscale-User-Login", "Tailscale-User-Name", "Tailscale-User-Profile-Pic" })
                context.Request.Headers.Remove(header);
            await next();
        });
    }

    public static bool Allows(HttpContext context, string host, string login)
    {
        var request = context.Request;
        var headers = request.Headers;
        if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) ||
            !string.Equals(request.Host.Value, host, StringComparison.OrdinalIgnoreCase) ||
            headers["X-Forwarded-Proto"].ToString() != "https" ||
            headers["Tailscale-User-Login"].Count != 1 ||
            !string.Equals(headers["Tailscale-User-Login"][0], login, StringComparison.OrdinalIgnoreCase))
            return false;

        // A link from outside the app can open a page, but it cannot trigger a
        // chargeable search or perform a write using the browser's tailnet identity.
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) return true;
        return string.Equals(headers.Origin.ToString(), "https://" + host, StringComparison.OrdinalIgnoreCase);
    }
}
