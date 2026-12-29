using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dse.Tests;

public sealed class ProfileExperienceUpdateTests
{
    private static readonly ActorAccess Actor = IdentityResolver.Demo;
    private static readonly RecordPartition Catalog = RecordPartition.Catalog(Actor.TenantId);
    private static readonly string Path = $"/api/v1/people/{Actor.PersonId}";
    private static WebApplicationFactory<Program> Factory() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Data:Mode", "Demo");
        builder.UseSetting("Ai:Mode", "Mock");
        builder.UseSetting("Ingestion:RunWorker", "false");
    });

    private static async Task<(StoredRecord Person, ExperienceEdit[] Edits)> Seed(IRecordStore store, int count)
    {
        var person = (await store.ReadAsync(Catalog, Actor.PersonId, default))!;
        var edits = Enumerable.Range(1, count).Select(i => new ExperienceEdit($"experience-{i:D3}",
            $"架空の訂正{i}・{new string('文', 100)}", new("2024-01", "2024-03", "month", 3))).ToArray();
        person.Value["experienceIds"] = RecordJson.Array(edits.Select(e => e.ExperienceId));
        RecordWrite Create(string id, ActorAccess owner)
        {
            var row = RecordJson.New("experience", id, owner.TenantId, owner.PrincipalId, owner.ScopeIds, DateTimeOffset.UtcNow);
            row["personId"] = owner.PersonId;
            row["description"] = "架空の原文";
            row["confirmationState"] = "ai_unconfirmed";
            row["skillInputHash"] = "old";
            return RecordWrite.Create(row);
        }
        foreach (var batch in edits.Select(e => Create(e.ExperienceId, Actor)).Chunk(100))
            await store.CommitAsync(Catalog, batch, default);
        await store.CommitAsync(Catalog, [RecordWrite.Replace(person.Value, person.ETag),
            Create("experience-archived", Actor), Create("experience-foreign", IdentityResolver.DemoPerson("demo-person-02")!)], default);
        return ((await store.ReadAsync(Catalog, Actor.PersonId, default))!, edits);
    }

    private static HttpRequestMessage Patch(string etag, byte[] body, string? path = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Patch, path ?? Path) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Content.Headers.ContentLength = body.Length;
        request.Headers.Add("If-Match", etag);
        request.Headers.Add("Idempotency-Key", "profile-many-edits-01");
        return request;
    }

    [Fact]
    public async Task More_than_one_hundred_experiences_are_corrected_once_and_queue_a_single_projection()
    {
        using var factory = Factory();
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IRecordStore>();
        var (person, edits) = await Seed(store, 101);
        var body = JsonSerializer.SerializeToUtf8Bytes(new ProfileUpdate("架空の本人", true, "correct", edits), ProjectionRules.Json);
        Assert.True(body.Length > 32 * 1024);
        using var first = await client.SendAsync(Patch(person.ETag, body));
        first.EnsureSuccessStatusCode();
        using var replay = await client.SendAsync(Patch(person.ETag, body));
        replay.EnsureSuccessStatusCode();
        Assert.Equal(first.Headers.ETag, replay.Headers.ETag);
        var updated = (await store.ReadAsync(Catalog, Actor.PersonId, default))!;
        Assert.Equal(first.Headers.ETag!.ToString(), updated.ETag);
        Assert.Equal(person.Value.Number("sourceVersion") + 1, updated.Value.Number("sourceVersion"));
        Assert.Null(updated.Value["activeVersion"]);
        Assert.Equal(edits.Select(e => e.ExperienceId), updated.Value.Strings("experienceIds"));
        var job = Assert.Single((await store.QueryAsync(Catalog, "job", null, null, 100, null, default)).Items).Value;
        Assert.Equal("projection", job.Text("jobType"));
        Assert.Equal(updated.Value.Text("projectionJobId"), job.Text("id"));
        Assert.Equal(updated.Value.Number("sourceVersion"), job.Number("aggregateVersion"));
        foreach (var edit in edits)
        {
            var row = (await store.ReadAsync(Catalog, edit.ExperienceId, default))!.Value;
            Assert.Equal(edit.Description, row.Text("description"));
            Assert.Equal(edit.Period, row["period"]!.Deserialize<ExperiencePeriod>(ProjectionRules.Json));
            Assert.Equal(2, row.Number("sourceVersion"));
            Assert.Equal("self_corrected", row.Text("confirmationState"));
            Assert.Null(row["skillInputHash"]);
        }
    }

    [Theory]
    [InlineData("duplicate", HttpStatusCode.BadRequest)]
    [InlineData("period", HttpStatusCode.BadRequest)]
    [InlineData("too-long", HttpStatusCode.BadRequest)]
    [InlineData("foreign", HttpStatusCode.Forbidden)]
    [InlineData("archived", HttpStatusCode.Forbidden)]
    public async Task Rejected_last_edit_leaves_the_entire_profile_unchanged(string fault, HttpStatusCode expected)
    {
        using var factory = Factory();
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IRecordStore>();
        var (person, edits) = await Seed(store, 21);
        var before = (await store.QueryAsync(Catalog, "experience", null, null, 100, null, default)).Items;
        edits[^1] = fault switch
        {
            "duplicate" => edits[^1] with { ExperienceId = edits[0].ExperienceId },
            "period" => edits[^1] with { Period = edits[^1].Period with { Months = 2 } },
            "too-long" => edits[^1] with { Description = new string('文', 8001) },
            _ => edits[^1] with { ExperienceId = "experience-" + fault }
        };
        var body = JsonSerializer.SerializeToUtf8Bytes(new ProfileUpdate("更新しない", false, "confirm", edits), ProjectionRules.Json);
        using var response = await client.SendAsync(Patch(person.ETag, body));
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.BadRequest ? "INVALID_INPUT" : "FORBIDDEN",
            (await response.Content.ReadFromJsonAsync<JsonObject>())!.Text("code"));
        Assert.Equal(person.ETag, (await store.ReadAsync(Catalog, Actor.PersonId, default))!.ETag);
        foreach (var row in before)
            Assert.Equal(row.ETag, (await store.ReadAsync(Catalog, row.Value.Text("id"), default))!.ETag);
        Assert.Empty((await store.QueryAsync(Catalog, "job", null, null, 100, null, default)).Items);
        Assert.Empty((await store.QueryAsync(Catalog, "idempotency", null, null, 100, null, default)).Items);
    }

    [Theory]
    [InlineData(10 * 1024 * 1024, "", HttpStatusCode.OK)]
    [InlineData(10 * 1024 * 1024 + 1, "", HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(32 * 1024 + 1, "/experiences", HttpStatusCode.RequestEntityTooLarge)]
    public async Task Only_the_profile_patch_accepts_bodies_through_ten_MiB(int size, string suffix, HttpStatusCode expected)
    {
        using var factory = Factory();
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IRecordStore>();
        var person = (await store.ReadAsync(Catalog, Actor.PersonId, default))!;
        // JSON whitespace isolates the transport limit from field-length validation.
        var payload = new byte[size];
        var json = JsonSerializer.SerializeToUtf8Bytes(new ProfileUpdate("架空の本人", true, "confirm", []), ProjectionRules.Json);
        json.CopyTo(payload, 0);
        payload.AsSpan(json.Length).Fill((byte)' ');
        using var response = await client.SendAsync(Patch(person.ETag, payload, Path + suffix));
        Assert.Equal(expected, response.StatusCode);
        if (!response.IsSuccessStatusCode)
        {
            Assert.Equal("PAYLOAD_TOO_LARGE", (await response.Content.ReadFromJsonAsync<JsonObject>())!.Text("code"));
            Assert.Equal(person.ETag, (await store.ReadAsync(Catalog, Actor.PersonId, default))!.ETag);
        }
    }
}
