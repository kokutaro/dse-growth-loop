using System.Text.Json.Nodes;
using Dse.Domain;

namespace Dse.Infrastructure;

// Uses the same durable store and transactional batches as the ordinary application.
// Only storage addresses change. Logical actor/tenant IDs remain unchanged for AI
// configuration and the common tenant-wide budget; authority is never copied.
public sealed class WorkflowRecordStore(IRecordStore shared,ActorAccess owner,string workflowId):IRecordStore
{
    private static string Hash(string value)=>ConversationService.Hash(value);
    private Task RequireBinding(CancellationToken ct)=>AccessFence.ValidateWorkflowBindingAsync(this,async()=>{
        var current=await new AuthorityProvider(new PrimaryRepository(shared)).PersonAsync(owner.TenantId,owner.PersonId,ct);
        if(current is null||current.PrincipalId!=owner.PrincipalId||current.AccessEpoch!=owner.AccessEpoch||!current.HasRole("member")||!current.HasRole("operator")||
            !current.Roles.ToHashSet(StringComparer.Ordinal).SetEquals(owner.Roles)||!current.ScopeIds.ToHashSet(StringComparer.Ordinal).SetEquals(owner.ScopeIds))throw new DomainException(403,"WORKFLOW_ACCESS_REVOKED");
    });
    private string Epoch(string value)=>Hash(workflowId+":"+value);
    private string Generation(string value)=>Hash(workflowId+":"+value)[..32];
    public ActorAccess MapActor(ActorAccess actor)
    {
        if(actor.TenantId!=owner.TenantId||actor.PrincipalId!=owner.PrincipalId||actor.PersonId!=owner.PersonId)throw new DomainException(404,"NOT_FOUND");
        var token=actor.AuthorityToken?.Split(':');
        return actor with{AccessEpoch=actor.AccessEpoch is null?null:Epoch(actor.AccessEpoch),AuthorityToken=token is {Length:2}?Generation(token[0])+":"+token[1]:null};
    }
    private RecordPartition Physical(RecordPartition logical)
    {
        if(!workflowId.StartsWith("wf-",StringComparison.Ordinal)||!RecordJson.IsId(workflowId)||workflowId==owner.TenantId)throw new ArgumentException("Invalid workflow namespace");
        if(logical.TenantId!=owner.TenantId||logical.Container is not ("catalog" or "conversations"))throw new ArgumentException("Workflow tenant mismatch");
        return logical.Container=="catalog"?RecordPartition.Catalog(workflowId):RecordPartition.Conversation(workflowId,"wfs-"+Hash(workflowId+":"+logical.Key)[..48]);
    }
    private static bool Authority(string id)=>id==AuthorityProvider.ControlId||id.StartsWith("authority-",StringComparison.Ordinal)||id.StartsWith("department-",StringComparison.Ordinal);
    private JsonObject Restore(JsonObject physical)
    {
        var value=physical.Copy();value["tenantId"]=owner.TenantId;
        if(value["workflowSessionId"] is JsonNode session){value["sessionId"]=session.DeepClone();value.Remove("workflowSessionId");}
        return value;
    }
    public async Task<StoredRecord?> ReadAsync(RecordPartition partition,string id,CancellationToken ct)
    {
        var target=Physical(partition);
        if(partition.Container=="catalog"&&id=="system-access-fence")return await shared.ReadAsync(partition,id,ct);
        await RequireBinding(ct);
        if(partition.Container=="catalog"&&Authority(id))
        {
            if(id!=AuthorityProvider.ControlId&&id!=AuthorityProvider.PersonId(owner.PersonId))return null;
            var actual=await shared.ReadAsync(partition,id,ct);if(actual is null)return null;
            var value=actual.Value.Copy();value["generation"]=Generation(value.Text("generation"));
            if(id!=AuthorityProvider.ControlId)value["accessEpoch"]=Epoch(value.Text("accessEpoch"));
            return new(value,actual.ETag);
        }
        var row=await shared.ReadAsync(target,id,ct);return row is null?null:new(Restore(row.Value),row.ETag);
    }
    public async Task<RecordPage> QueryAsync(RecordPartition partition,string kind,string? field,string? parent,int size,string? token,CancellationToken ct)
    {
        var target=Physical(partition);
        if(kind is "personAuthority" or "authorityControl" or "department")throw new DomainException(409,"WORKFLOW_AUTHORITY_READ_ONLY");
        await RequireBinding(ct);
        var page=await shared.QueryAsync(target,kind,field,parent,size,token,ct);
        return new(page.Items.Select(row=>new StoredRecord(Restore(row.Value),row.ETag)).ToArray(),page.ContinuationToken);
    }
    public Task CommitAsync(RecordPartition partition,IReadOnlyList<RecordWrite> writes,CancellationToken ct) =>
        Commit(partition, writes, ct, profile: false);
    public Task CommitProfileAsync(RecordPartition partition,IReadOnlyList<RecordWrite> writes,CancellationToken ct) =>
        Commit(partition, writes, ct, profile: true);
    private async Task Commit(RecordPartition partition,IReadOnlyList<RecordWrite> writes,CancellationToken ct,bool profile)
    {
        var target=Physical(partition);
        if (profile) BatchRules.ValidateProfile(partition, writes);
        else BatchRules.Validate(partition,writes);
        if(writes.Any(w=>w.Value.Text("id")=="system-access-fence"))
        {
            if(partition.Container!="catalog"||writes.Count!=1||writes[0].Value.Text("kind")!="accessFence")throw new DomainException(409,"WORKFLOW_MIXED_SYSTEM_BATCH");
            await shared.CommitAsync(partition,writes,ct);return;
        }
        if(writes.Any(w=>Authority(w.Value.Text("id"))||w.Value.Text("kind") is "personAuthority" or "authorityControl" or "department"))throw new DomainException(409,"WORKFLOW_AUTHORITY_READ_ONLY");
        await RequireBinding(ct);
        var mapped=writes.Select(w=>{
            var value=w.Value.Copy();value["tenantId"]=workflowId;
            if(value.Text("sessionId") is {Length:>0} session)
            {
                value["workflowSessionId"]=session;
                value["sessionId"]="wfs-"+Hash(workflowId+":"+session)[..48];
            }
            return new RecordWrite(value,w.IfMatch);
        }).ToArray();
        if (profile) await shared.CommitProfileAsync(target, mapped, ct);
        else await shared.CommitAsync(target,mapped,ct);
    }
}
