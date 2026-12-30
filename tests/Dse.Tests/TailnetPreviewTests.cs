using System.Net;
using Dse.Api;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Dse.Tests;

public sealed class TailnetPreviewTests
{
    private const string Host = "example.demo.ts.net";
    private const string Owner = "owner@example.invalid";

    private static DefaultHttpContext Request()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Host = new HostString(Host);
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        context.Request.Headers["Tailscale-User-Login"] = Owner;
        context.Request.Method = "GET";
        return context;
    }

    [Fact]
    public void A_private_link_can_be_opened_only_by_the_serve_owner_via_loopback()
    {
        var context = Request();
        Assert.True(TailnetPreview.Allows(context, Host, Owner));
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        Assert.False(TailnetPreview.Allows(context, Host, Owner));
        context.Connection.RemoteIpAddress = null;
        Assert.False(TailnetPreview.Allows(context, Host, Owner));
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers["Tailscale-User-Login"] = "other@example.invalid";
        Assert.False(TailnetPreview.Allows(context, Host, Owner));
        context.Request.Headers.Append("Tailscale-User-Login", Owner);
        Assert.False(TailnetPreview.Allows(context, Host, Owner));
        context.Request.Headers.Remove("Tailscale-User-Login");
        Assert.False(TailnetPreview.Allows(context, Host, Owner));
    }

    [Fact]
    public void Independent_preview_requires_matching_host_and_origin_including_port()
    {
        const string lab = Host + ":9444";
        var context = Request();
        context.Request.Method = "POST";
        context.Request.Host = new HostString(Host, 9444);
        context.Request.Headers.Origin = "https://" + Host;
        Assert.False(TailnetPreview.Allows(context, lab, Owner));
        context.Request.Headers.Origin = "https://" + lab;
        Assert.True(TailnetPreview.Allows(context, lab, Owner));
        Assert.False(TailnetPreview.Allows(context, Host, Owner));
        context.Request.Host = new HostString(Host);
        Assert.False(TailnetPreview.Allows(context, lab, Owner));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    [InlineData("PUT")]
    public void Writes_and_paid_requests_require_the_preview_origin(string method)
    {
        var context = Request();
        context.Request.Method = method;
        foreach (var origin in new[] { "", "null", "https://different.invalid", "https://" + Host + ":8443", "http://" + Host })
        {
            context.Request.Headers.Origin = origin;
            Assert.False(TailnetPreview.Allows(context, Host, Owner));
        }
        context.Request.Headers.Origin = "https://" + Host;
        Assert.True(TailnetPreview.Allows(context, Host, Owner));
        context.Request.Host = new HostString("localhost");
        Assert.False(TailnetPreview.Allows(context, Host, Owner));
        context.Request.Host = new HostString(Host);
        context.Request.Headers["X-Forwarded-Proto"] = "http";
        Assert.False(TailnetPreview.Allows(context, Host, Owner));
    }
}
