using Dse.Domain;
using Dse.Infrastructure;

public static class IdentityDisclosureEndpoints
{
    private static ActorAccess Actor(HttpContext context, IConfiguration configuration) => RecordEndpoints.Actor(context);
    public static void MapIdentityDisclosure(this RouteGroupBuilder api)
    {
        api.MapGet("/workspace/rooms/{roomId}/identity-consent", (string roomId, HttpContext context, IdentityDisclosureService service, IConfiguration configuration) =>
            new IdentityDisclosureResult(service, Actor(context, configuration), roomId));
        api.MapPost("/workspace/rooms/{roomId}/identity-consent", (string roomId, IdentityDisclosureConsent input,
            HttpContext context, IdentityDisclosureService service, IConfiguration configuration) =>
            new IdentityDisclosureResult(service, Actor(context, configuration), roomId, input,
                context.Request.Headers["Idempotency-Key"].ToString(), context.Request.Headers.IfMatch.ToString()));
    }
}
public sealed class IdentityDisclosureResult(IdentityDisclosureService service, ActorAccess actor, string roomId,
    IdentityDisclosureConsent? input = null, string key = "", string etag = "") : IResult
{
    public async Task ExecuteAsync(HttpContext context)
    {
        var client = context.RequestAborted;
        client.ThrowIfCancellationRequested();
        using var completion = input is null ? new CancellationTokenSource(TimeSpan.FromMinutes(1)) : null;
        Task<bool> Serialize(IdentityDisclosureView body, CancellationToken work)
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.ETag = body.Etag;
            return WorkspaceResponse.WriteAsync(context, Results.Ok(body), work, completion is not null);
        }
        if (input is null) await service.ConsumeAsync(actor, roomId, Serialize, completion!.Token);
        else await service.ChangeConsumeAsync(actor, roomId, key, etag, input, Serialize, client);
    }
}
