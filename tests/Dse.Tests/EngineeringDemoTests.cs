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

public class EngineeringDemoTests
{
    private static WebApplicationFactory<Program> Factory(bool enabled) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development").UseSetting("Data:Mode", "Demo");
            if (enabled) b.UseSetting("Data:EngineeringDemo", "true");
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Explicit_demo_switch_controls_the_role_list_and_upload_identity(bool enabled)
    {
        using var factory = Factory(enabled);
        using var client = factory.CreateClient();
        var config = await client.GetFromJsonAsync<JsonObject>("/api/config");
        var roles = config!["demoEngineers"]!.AsArray();
        Assert.Equal(enabled ? 4 : 0, roles.Count);
        Assert.Equal(roles.Count, roles.Select(x => x!["personId"]!.GetValue<string>()).Distinct().Count());
        Assert.All(roles, option => Assert.Equal(2, option!.AsObject().Count));
        foreach (var option in EngineeringDemo.Options)
        {
            client.DefaultRequestHeaders.Clear();
            client.DefaultRequestHeaders.Add("X-Demo-Person", option.PersonId);
            var result = await client.GetAsync("/api/v1/upload-context");
            if (!enabled)
            {
                Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
                continue;
            }
            result.EnsureSuccessStatusCode();
            var context = (await result.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Equal(option.PersonId, context.Text("personId"));
            Assert.False(context["canReviewSkills"]!.GetValue<bool>());
            var profile = (await client.GetFromJsonAsync<JsonObject>("/api/v1/people/" + option.PersonId))!;
            Assert.Empty(profile.Strings("experienceIds"));
            Assert.True(profile["available"]!.GetValue<bool>());
            Assert.Equal(HttpStatusCode.Forbidden,
                (await client.GetAsync("/api/v1/people/demo-person-02/experiences")).StatusCode);
        }
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("X-Demo-Person", "demo-person-08");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/upload-context")).StatusCode);
    }

    [Fact]
    public async Task Independent_catalog_has_one_owner_four_engineers_and_no_unrelated_fixtures()
    {
        using var normal = Factory(true);
        using var factory = normal.WithWebHostBuilder(b => b.UseSetting("Data:EngineeringOnly", "true")
            .UseSetting("BusinessAnalysis:DemoFixtures", "true"));
        using var client = factory.CreateClient();
        var config = await client.GetFromJsonAsync<JsonObject>("/api/config");
        Assert.True(config!["demoEngineersOnly"]!.GetValue<bool>());
        var store = factory.Services.GetRequiredService<IRecordStore>();
        var partition = RecordPartition.Catalog("demo");
        var allowed = EngineeringDemo.Options.Select(p => p.PersonId).Append("demo-person-01").Order().ToArray();
        var people = await store.QueryAsync(partition, "person", null, null, 12, null, default);
        Assert.Equal(allowed, people.Items.Select(p => p.Value.Text("id")).Order());
        var auth = await store.QueryAsync(partition, "personAuthority", null, null, 12, null, default);
        Assert.Equal(allowed, auth.Items.Select(p => p.Value.Text("personId")).Order());
        foreach (var kind in new[] { "searchUnit", "document", "knowledge", "aiRun" })
            Assert.Empty((await store.QueryAsync(partition, kind, null, null, 1, null, default)).Items);
        foreach (var id in allowed.Concat(["demo-person-02", "demo-person-03", "demo-person-08"]))
        {
            client.DefaultRequestHeaders.Clear();
            client.DefaultRequestHeaders.Add("X-Demo-Person", id);
            var result = await client.GetAsync("/api/v1/upload-context");
            Assert.Equal(allowed.Contains(id) ? HttpStatusCode.OK : HttpStatusCode.Forbidden, result.StatusCode);
        }
    }

    [Fact]
    public async Task Independent_mode_refuses_a_standard_catalog_without_mutating_it()
    {
        var store = new MemoryRecordStore();
        var partition = RecordPartition.Catalog("demo");
        await DemoRecords.SeedAsync(store, "demo", default);
        var before = await store.ReadAsync(partition, AuthorityProvider.ControlId, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => EngineeringDemo.SeedOwnerAsync(store, default));
        Assert.Equal(before!.ETag, (await store.ReadAsync(partition, AuthorityProvider.ControlId, default))!.ETag);
        Assert.Null(await store.ReadAsync(partition, "demo-person-04", default));
    }

    [Fact]
    public async Task Reopening_existing_store_preserves_uploads_disabled_access_and_existing_identities()
    {
        var store = new MemoryRecordStore();
        var partition = RecordPartition.Catalog("demo");
        await DemoRecords.SeedAsync(store, "demo", default);
        var existing = await store.ReadAsync(partition, "demo-person-02", default);
        var control = await store.ReadAsync(partition, AuthorityProvider.ControlId, default);
        await EngineeringDemo.SeedAsync(store, default);
        const string id = "demo-person-04";
        var profile = (await store.ReadAsync(partition, id, default))!;
        var auth = (await store.ReadAsync(partition, AuthorityProvider.PersonId(id), default))!;
        profile.Value["experienceIds"] = RecordJson.Array(["registered-experience"]);
        auth.Value["enabled"] = false;
        await store.CommitAsync(partition, [RecordWrite.Replace(profile.Value, profile.ETag),
            RecordWrite.Replace(auth.Value, auth.ETag)], default);
        await EngineeringDemo.SeedAsync(store, default);
        var after = await store.ReadAsync(partition, id, default);
        Assert.Equal("registered-experience", Assert.Single(after!.Value.Strings("experienceIds")));
        Assert.Null(await new AuthorityProvider(new PrimaryRepository(store)).PersonAsync("demo", id, default));
        Assert.Equal(existing!.ETag, (await store.ReadAsync(partition, "demo-person-02", default))!.ETag);
        Assert.Equal(control!.ETag, (await store.ReadAsync(partition, AuthorityProvider.ControlId, default))!.ETag);
        Assert.Equal(4, (await store.QueryAsync(partition, "searchUnit", null, null, 30, null, default)).Items.Length);
    }
}
