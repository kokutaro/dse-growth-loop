using Dse.Domain;
using Dse.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dse.Tests;

public sealed class ProfileDisconnectTests
{
    private static WebApplicationFactory<Program> Factory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Data:Mode", "Demo");
        });

    private sealed class DisconnectStream(CancellationTokenSource stop) : MemoryStream
    {
        private Task Disconnect()
        {
            stop.Cancel();
            return Task.FromCanceled(stop.Token);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => Disconnect();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => new(Disconnect());
    }

    [Theory]
    [InlineData("/api/v1/upload-context")]
    [InlineData("/api/v1/people/{id}")]
    [InlineData("/api/v1/people/{id}/experiences")]
    [InlineData("/api/v1/workspace/capabilities")]
    [InlineData("/api/v1/workspace/challenges")]
    [InlineData("/api/v1/workspace/rooms/{id}")]
    [InlineData("/api/v1/workspace/rooms/{id}/messages")]
    [InlineData("/api/v1/workspace/rooms/{id}/knowledge")]
    [InlineData("/api/v1/workspace/rooms/{roomId}/identity-consent")]
    public async Task Leaving_profile_during_response_does_not_block_later_reads(string route)
    {
        using var app = Factory();
        using var client = app.CreateClient();
        using var scope = app.Services.CreateScope();
        using var stop = new CancellationTokenSource();
        using var stream = new DisconnectStream(stop);
        var endpoint = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == route && e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains("GET"));
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider, RequestAborted = stop.Token };
        context.Request.Method = "GET";
        context.Request.RouteValues["id"] = IdentityResolver.Demo.PersonId;
        if (route.Contains("/workspace/rooms/"))
        {
            var workspace = scope.ServiceProvider.GetRequiredService<AnonymousWorkspaceService>();
            var challenge = await workspace.CreateAsync(IdentityResolver.Demo, Guid.NewGuid().ToString("N"),
                new("検査機の相談", "撮像時の位置ずれを調べたいです。"), default);
            context.Request.RouteValues["id"] = challenge.RoomId;
            context.Request.RouteValues["roomId"] = challenge.RoomId;
        }
        context.Items[typeof(ActorAccess)] = IdentityResolver.Demo;
        context.Response.Body = stream;

        try { await endpoint.RequestDelegate!(context); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Assert.True(stop.IsCancellationRequested);
        using var next = await client.GetAsync("/api/v1/upload-context");
        next.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workspace_finishes_mapping_after_disconnect_but_never_unlocks_an_unknown_result(bool fail)
    {
        using var app = Factory();
        using var stop = new CancellationTokenSource();
        var service = app.Services.GetRequiredService<AnonymousWorkspaceService>();
        var context = new DefaultHttpContext { RequestAborted = stop.Token };
        context.Request.Method = "GET";
        var result = new AnonymousWorkspaceResult(service, IdentityResolver.Demo, null, (_, token) =>
        {
            stop.Cancel();
            Assert.True(token.CanBeCanceled);
            Assert.False(token.IsCancellationRequested);
            if (fail) throw new OperationCanceledException("unconfirmed data operation");
            return Task.FromResult(Results.Ok("must not send"));
        });
        if (fail) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result.ExecuteAsync(context));
        else await result.ExecuteAsync(context);
        var fence = await app.Services.GetRequiredService<IRecordStore>()
            .ReadAsync(RecordPartition.Catalog("demo"), "system-access-fence", default);
        Assert.Equal(fail, fence!.Value["holder"] is not null);
    }
}
