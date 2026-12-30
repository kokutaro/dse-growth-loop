using Dse.Domain;
using Dse.Infrastructure;
using Xunit;

namespace Dse.Tests;

public sealed class AccessFenceAcquisitionTests
{
    private static readonly RecordPartition Catalog = RecordPartition.Catalog("demo");
    private const string FenceId = "system-access-fence";

    // Inject disconnects at the exact storage boundaries, without relying on scheduling delays.
    private sealed class AcquisitionProbe(IPrimaryRepository inner) : IPrimaryRepository
    {
        public Action? AfterInitialRead { get; init; }
        public Action? AfterCommit { get; init; }
        public Func<StoredRecord, StoredRecord?>? Confirm { get; init; }
        public int Writes { get; private set; }
        public CancellationToken AcquisitionToken { get; private set; }
        public CancellationToken ConfirmationToken { get; private set; }

        public async Task<StoredRecord?> ReadAsync(RecordPartition partition, string id, CancellationToken ct)
        {
            if (Writes == 0)
            {
                var initial = await inner.ReadAsync(partition, id, ct);
                AfterInitialRead?.Invoke();
                return initial;
            }
            ConfirmationToken = ct;
            var held = await inner.ReadAsync(partition, id, ct);
            return Confirm is null ? held : Confirm(held!);
        }

        public async Task CommitAsync(RecordPartition partition, IReadOnlyList<RecordWrite> writes, CancellationToken ct)
        {
            Writes++;
            if (Writes == 1) AcquisitionToken = ct;
            await inner.CommitAsync(partition, writes, ct);
            if (Writes == 1) AfterCommit?.Invoke();
        }

        public Task<RecordPage> QueryAsync(RecordPartition p, string kind, string? field, string? parent, int size, string? cursor, CancellationToken ct) =>
            inner.QueryAsync(p, kind, field, parent, size, cursor, ct);
    }

    [Fact]
    public async Task Cancellation_after_initial_read_does_not_start_a_write()
    {
        using var stop = new CancellationTokenSource();
        var repository = new PrimaryRepository(new MemoryRecordStore());
        var probe = new AcquisitionProbe(repository) { AfterInitialRead = stop.Cancel };
        var fence = new AccessFence(probe);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fence.RunAsync<int>("demo",
            _ => throw new InvalidOperationException("Action must not start"), stop.Token));
        Assert.Equal(0, probe.Writes);
        Assert.Null(await repository.ReadAsync(Catalog, FenceId, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Local_disconnect_before_callback_releases_only_the_confirmed_acquisition(bool afterReadBack)
    {
        var directory = Directory.CreateTempSubdirectory("dse-fence-acquisition-");
        try
        {
            using var stop = new CancellationTokenSource();
            PrimaryRepository Open() => new(new LocalRecordStore(new LocalIngestionFiles(directory.FullName)));
            var probe = new AcquisitionProbe(Open())
            {
                AfterCommit = () => { if (!afterReadBack) stop.Cancel(); },
                Confirm = row => { if (afterReadBack) stop.Cancel(); return row; }
            };
            var fence = new AccessFence(probe);
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fence.RunAsync<int>("demo",
                _ => throw new InvalidOperationException("Action must not start"), stop.Token));
            Assert.Equal(stop.Token, error.CancellationToken);
            Assert.NotEqual(stop.Token, probe.AcquisitionToken);
            Assert.True(probe.AcquisitionToken.CanBeCanceled);
            Assert.Equal(probe.AcquisitionToken, probe.ConfirmationToken);
            Assert.Equal(2, probe.Writes);
            var reopened = Open();
            var released = (await reopened.ReadAsync(Catalog, FenceId, default))!;
            Assert.Null(released.Value["holder"]);
            Assert.Equal("released", released.Value["ownerTrace"]!["state"]!.GetValue<string>());
            Assert.True(await new AccessFence(reopened).RunAsync("demo", _ => Task.FromResult(true), default));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("foreign-holder")]
    [InlineData("wrong-tenant")]
    [InlineData("wrong-etag")]
    [InlineData("invalid-etag")]
    public async Task Unconfirmed_ownership_never_runs_or_releases_even_if_client_disconnected(string fault)
    {
        using var stop = new CancellationTokenSource();
        var repository = new PrimaryRepository(new MemoryRecordStore());
        var probe = new AcquisitionProbe(repository)
        {
            AfterCommit = stop.Cancel,
            Confirm = row =>
            {
                if (fault == "missing") return null;
                if (fault == "foreign-holder") row.Value["holder"] = "another-holder";
                if (fault == "wrong-tenant") row.Value["tenantId"] = "other";
                if (fault == "wrong-etag") return row with { ETag = "\"other\"" };
                if (fault == "invalid-etag") { row.Value["etag"] = "*"; return row with { ETag = "*" }; }
                return row;
            }
        };
        var error = await Assert.ThrowsAsync<DomainException>(() => new AccessFence(probe).RunAsync<int>("demo",
            _ => throw new InvalidOperationException("Action must not start"), stop.Token));
        Assert.Equal("DEPENDENCY_UNAVAILABLE", error.Code);
        Assert.Equal(1, probe.Writes);
        Assert.NotNull((await repository.ReadAsync(Catalog, FenceId, default))!.Value["holder"]);
    }

    [Fact]
    public async Task Independent_confirmation_deadline_does_not_unlock_an_unknown_acquisition()
    {
        var repository = new PrimaryRepository(new MemoryRecordStore());
        var clock = new ManualPipelineClock();
        var probe = new AcquisitionProbe(repository) { AfterCommit = () => clock.Advance(TimeSpan.FromSeconds(11)) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new AccessFence(probe, clock).RunAsync<int>("demo",
            _ => throw new InvalidOperationException("Action must not start"), default));
        Assert.True(probe.AcquisitionToken.IsCancellationRequested);
        Assert.Equal(1, probe.Writes);
        Assert.NotNull((await repository.ReadAsync(Catalog, FenceId, default))!.Value["holder"]);
    }

    [Fact]
    public async Task Requested_cancellation_inside_general_callback_retains_the_fence()
    {
        using var stop = new CancellationTokenSource();
        var repository = new PrimaryRepository(new MemoryRecordStore());
        var fence = new AccessFence(repository);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fence.RunAsync("demo", ct =>
        {
            stop.Cancel();
            return Task.FromCanceled<int>(ct);
        }, stop.Token));
        Assert.NotNull((await repository.ReadAsync(Catalog, FenceId, default))!.Value["holder"]);
        var blocked = await Assert.ThrowsAsync<DomainException>(() => fence.RunAsync("demo", _ => Task.FromResult(true), default));
        Assert.Equal("ACCESS_BUSY", blocked.Code);
    }
}
