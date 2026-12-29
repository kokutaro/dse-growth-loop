using Dse.Domain;

namespace Dse.Infrastructure;

// Only the local Development/Demo catalog can opt in. Skills and projections
// always come from normal document ingestion, never from these role labels.
public static class EngineeringDemo
{
    private static readonly (string PersonId, string Label, string Name)[] People =
    [
        ("demo-person-04", "機械設計 M01", "水野 拓海"),
        ("demo-person-05", "機械設計 M02", "小森 紗季"),
        ("demo-person-06", "電子技術 E01", "江森 直樹"),
        ("demo-person-07", "電子技術 E02", "星野 葵")
    ];
    public sealed record Option(string PersonId, string Label);
    public static Option[] Options => People.Select(p => new Option(p.PersonId, p.Label)).ToArray();
    public static ActorAccess? Actor(string id) => People.Any(p => p.PersonId == id)
        ? new("demo", "principal-demo-" + id[^2..], id, ["member"], ["demo"]) : null;

    // Keep the four-person evaluation separate from the usual search fixtures.
    // Refuse an incompatible catalog before writing anything to it.
    internal static async Task SeedOwnerAsync(IRecordStore store, CancellationToken ct)
    {
        var partition = RecordPartition.Catalog("demo");
        var actor = IdentityResolver.Demo;
        var expected = People.Select(p => p.PersonId).Append(actor.PersonId).ToHashSet(StringComparer.Ordinal);
        foreach (var (kind, key) in new[] { ("person", "id"), ("personAuthority", "personId") })
        {
            var records = await store.QueryAsync(partition, kind, null, null, expected.Count + 1, null, ct);
            if (records.Items.Length > expected.Count || records.Items.Any(r => !expected.Contains(r.Value.Text(key))))
                throw new InvalidOperationException("協力者4人の検証には専用の保存先を指定してください。");
        }
        if (await store.ReadAsync(partition, AuthorityProvider.ControlId, ct) is not null) return;
        if (await store.ReadAsync(partition, actor.PersonId, ct) is not null)
            throw new DomainException(503, "DUMMY_AUTHORITY_RESET_REQUIRED");
        await AuthorityProvider.InitializeAsync(store, "demo",
            [new IdentityBinding("demo", "", actor.PrincipalId, actor.PersonId, actor.Roles, true)],
            [new AccessGrant(actor.PrincipalId, actor.ScopeIds)], ct);
        var owner = DemoRecords.Create("demo").Single(r => r.Text("id") == actor.PersonId);
        await store.CommitAsync(partition, [RecordWrite.Create(owner)], ct);
    }

    internal static async Task SeedAsync(IRecordStore store, CancellationToken ct)
    {
        var partition = RecordPartition.Catalog("demo");
        var control = await new AuthorityProvider(new PrimaryRepository(store)).ControlAsync("demo", ct);
        var now = DateTimeOffset.UtcNow;
        List<RecordWrite> writes = [];
        foreach (var (id, _, name) in People)
        {
            // Never reset availability, restore access, or replace prior uploads.
            var auth = await store.ReadAsync(partition, AuthorityProvider.PersonId(id), ct);
            var profile = await store.ReadAsync(partition, id, ct);
            if (auth is not null || profile is not null) continue;
            var actor = Actor(id)!;
            var binding = new IdentityBinding("demo", "", actor.PrincipalId, id, actor.Roles, true);
            var authority = AuthorityProvider.InitialAuthority(binding, actor.ScopeIds, control.Value.Text("generation"), now);
            var person = RecordJson.New("person", id, "demo", actor.PrincipalId, actor.ScopeIds, now);
            person["activeVersion"] = 1;
            person["accessVersion"] = 1;
            DemoRecords.InitializePerson(person, name);
            writes.Add(RecordWrite.Create(authority));
            writes.Add(RecordWrite.Create(person));
        }
        if (writes.Count > 0) await store.CommitAsync(partition, writes, ct);
    }
}
