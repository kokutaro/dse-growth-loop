using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dse.Tests;

public sealed class ActiveExperienceTests
{
    [Fact]
    public async Task Only_current_readable_experiences_are_listed_across_pages_after_revision()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Data:Mode", "Demo");
            builder.UseSetting("Ai:Mode", "Mock");
            builder.UseSetting("Ingestion:RunWorker", "false");
        });
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPrimaryRepository>();
        var actor = IdentityResolver.Demo;
        var partition = RecordPartition.Catalog(actor.TenantId);
        var person = (await repository.ReadAsync(partition, actor.PersonId, default))!;
        JsonObject Experience(string id)
        {
            var row = RecordJson.New("experience", id, actor.TenantId, actor.PrincipalId, actor.ScopeIds, DateTimeOffset.UtcNow);
            row["personId"] = actor.PersonId;
            row["documentId"] = "fixture-workbook";
            return row;
        }

        // A normal revision retains the old row without a generationSupersededBy marker.
        var old = Experience("experience-1-old");
        var current = Experience("experience-2-current");
        var restricted = Experience("experience-3-restricted");
        restricted["scopeIds"] = RecordJson.Array(["outside-scope"]);
        var superseded = Experience("experience-4-superseded");
        superseded["generationSupersededBy"] = "fixture-generation";
        person.Value["experienceIds"] = RecordJson.Array([current.Text("id"), restricted.Text("id"), superseded.Text("id")]);
        await repository.CommitAsync(partition, [
            RecordWrite.Replace(person.Value, person.ETag), RecordWrite.Create(old), RecordWrite.Create(current),
            RecordWrite.Create(restricted), RecordWrite.Create(superseded)
        ], default);

        var path = $"/api/v1/people/{actor.PersonId}/experiences?pageSize=1";
        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var page = (await client.GetFromJsonAsync<JsonObject>(path + (cursor is null ? "" : "&continuationToken=" + Uri.EscapeDataString(cursor))))!;
            ids.AddRange(page["items"]!.AsArray().Select(row => row!.AsObject().Text("id")));
            cursor = page["continuationToken"]?.GetValue<string>();
        } while (cursor is not null);
        Assert.Equal([current.Text("id")], ids);
        Assert.NotNull(await repository.ReadAsync(partition, old.Text("id"), default));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/people/demo-person-02/experiences")).StatusCode);
    }
}
