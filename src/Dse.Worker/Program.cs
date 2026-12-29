using Dse.Infrastructure;
using Dse.Domain;
using Microsoft.Extensions.Configuration;

var command = args.Length == 0 ? "--consume" : args[0];
if (args.Length == 1 && command == "--abandon-local-match")
{
    // Offline maintenance only. Do not start a host, seed fixtures or construct a model client.
    try
    {
        var config = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await LocalRecordStore.AbandonCancelledMatchAsync(config, deadline.Token);
        Console.WriteLine("Local match abandoned. Provider outcome and charges remain unknown. No request sent.");
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error is DomainException refusal ? refusal.Code : "LOCAL_MATCH_ABANDONMENT_FAILED");
        Environment.ExitCode = 1;
    }
    return;
}
if (args.Length == 1 && command == "--export-business-validation")
{
    // Environment-only preflight: do not create a Host, file watcher, service or credential.
    var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
    var development = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") == "Development";
    try
    {
        var options = BusinessAnalysisValidationExport.Validate(configuration, development);
        // Deliberately do not register AddCatalog/AddIngestion: no credentials, bootstrap or remote fallback.
        var store = new LocalRecordStore(new LocalIngestionFiles(configuration["Data:LocalPath"]!));
        var repository = new PrimaryRepository(store);
        var authority = new AuthorityProvider(repository, configuration);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var actor = await authority.PersonAsync("demo", options.PersonId, deadline.Token) ?? throw new DomainException(403, "FORBIDDEN");
        var analysis = new BusinessAnalysisService(repository, store, new AccessFence(repository),
            new BusinessAnalysisDrafter(configuration), configuration, TimeProvider.System);
        await new BusinessAnalysisValidationExport(analysis, authority).ExportAsync(configuration, development, actor, deadline.Token);
        Console.WriteLine("Synthetic validation report saved.");
    }
    catch (Exception error)
    {
        // Never emit paths, report bodies, endpoint/configuration or exception messages to shared logs.
        Console.Error.WriteLine(error is DomainException domain ? domain.Code : "VALIDATION_EXPORT_FAILED");
        Environment.ExitCode = 1;
    }
    return;
}
if(args.Length==1&&command is "--worker-trial-plan" or "--worker-trial-inspect" or "--worker-trial-prepare" or "--worker-trial-duplicate")
{
    var trial=Host.CreateApplicationBuilder([]);
    using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));
    try{Console.WriteLine((await WorkerTrialOperations.RunAsync(command["--worker-trial-".Length..],trial.Configuration,null,deadline.Token)).ToJsonString());}
    catch(Exception error)
    {
        Console.WriteLine(WorkerTrialOperations.FailureReport(error).ToJsonString());
        Environment.ExitCode=1;
    }
    return;
}
if (args.Length == 1 && command == "--ai-search-preflight")
{
    var local = Host.CreateApplicationBuilder([]);
    var report = AiSearchPreflight.Check(local.Configuration);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
    Environment.ExitCode = report.Ready ? 0 : 1;
    return;
}
if (args.Length == 1 && command is "--dummy-authority-plan" or "--dummy-authority-apply")
{
    var bootstrap = Host.CreateApplicationBuilder([]);
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    try
    {
        Console.WriteLine("DummyAuthorityBootstrap " + (await DummyAuthorityBootstrap.RunAzureAsync(bootstrap.Configuration,
            command == "--dummy-authority-apply", deadline.Token)).ToJsonString());
    }
    catch (Exception e)
    {
        // No Cosmos response body, endpoint, binding, credential or exception message in CLI output.
        Console.WriteLine("DummyAuthorityBootstrap " + new System.Text.Json.Nodes.JsonObject
        {
            ["status"] = "failed", ["errorCode"] = e is DomainException d ? d.Code : "DUMMY_BOOTSTRAP_FAILED",
            ["exceptionClass"] = e.GetType().Name
        }.ToJsonString());
        Environment.ExitCode = 1;
    }
    return;
}
if (args.Length == 1 && command.StartsWith("--organization-", StringComparison.Ordinal))
{
    var local = Host.CreateApplicationBuilder([]);
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    await OrganizationCommands.RunAsync(command, local.Configuration, local.Environment.IsDevelopment(), deadline.Token);
    return;
}
if (args.Length > 1 || command is not ("--consume" or "--once" or "--seed-demo" or "--recover-fence" or "--reconcile" or "--jobs" or "--cleanup-staging" or "--ai-smoke" or "--chat-smoke" or "--connection-smoke" or "--recover-ai-slot" or "--publish-knowledge" or "--analyze-business" or "--inspect-business-analysis-recovery" or "--recover-business-analysis" or "--inspect-generation"))
    throw new ArgumentException("--consume / --once / --seed-demo / --recover-fence / --reconcile / --jobs / --cleanup-staging / --ai-smoke / --connection-smoke / --recover-ai-slot / --publish-knowledge / --analyze-business / --inspect-business-analysis-recovery / --recover-business-analysis");
var builder = Host.CreateApplicationBuilder([]);
// Validate offline/Live switches before creating storage, credentials, or transports.
if (command == "--analyze-business") BusinessAnalysisLiveRuntime.ValidateForStart(builder.Configuration);
if (command is "--inspect-business-analysis-recovery" or "--recover-business-analysis")
    BusinessAnalysisCommands.ValidateRecovery(builder.Configuration, builder.Environment.IsDevelopment(), command == "--recover-business-analysis");
if (command == "--analyze-business" && builder.Configuration["Data:Mode"] == "Demo" && string.IsNullOrWhiteSpace(builder.Configuration["Data:LocalPath"]))
    throw new InvalidOperationException("Business analysis worker requires Data__LocalPath for persistent run idempotency.");
if (command == "--ai-smoke") AiSmoke.Validate(builder.Configuration);
if (command == "--chat-smoke") ChatSmoke.Validate(builder.Configuration);
if (command == "--connection-smoke")
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
    if (!await ConnectionSmoke.RunAsync(builder.Configuration, deadline.Token)) Environment.ExitCode = 1;
    return;
}
builder.Services.AddCatalog(builder.Configuration, builder.Environment.IsDevelopment());
builder.Services.AddIngestion(builder.Configuration);
if (command == "--consume") builder.Services.AddHostedService<IngestionBackgroundService>();
using var host = builder.Build();
if (command == "--consume") { await host.RunAsync(); return; }
var tenant = builder.Configuration["Auth:TenantId"] ?? (builder.Configuration["Data:Mode"] == "Demo" ? "demo" : null);
if (string.IsNullOrWhiteSpace(tenant) || !RecordJson.IsId(tenant)) throw new InvalidOperationException("Auth__TenantId が必要です。");
// Only progress on a multi-batch workbook extends --once. Keep enough time
// after its idle deadline to persist the outcome and settle the queue notice.
var commandTimeout = TimeSpan.FromMinutes(command == "--chat-smoke" ? 15 : 4);
using var timeout = new CancellationTokenSource(commandTimeout);
var ct = timeout.Token;
switch (command)
{
    case "--inspect-generation":
        var inspectPerson=builder.Configuration["Recovery:PersonId"];
        var inspectGeneration=builder.Configuration["Recovery:GenerationId"];
        if(!RecordJson.IsId(inspectPerson??"")||!RecordJson.IsId(inspectGeneration??""))throw new ArgumentException("Recovery__PersonId / GenerationId required");
        var inspectionActor=await host.Services.GetRequiredService<AuthorityProvider>().PersonAsync(tenant,inspectPerson!,ct)??throw new DomainException(403,"FORBIDDEN");
        Console.WriteLine((await new GenerationDiagnostics(host.Services.GetRequiredService<IRecordStore>(),builder.Configuration).InspectAsync(inspectionActor,inspectGeneration!,ct)).ToJsonString());
        break;
    case "--analyze-business":
        var analysisPerson = builder.Configuration["BusinessAnalysis:PersonId"];
        var analysisRun = builder.Configuration["BusinessAnalysis:RunId"];
        if (string.IsNullOrWhiteSpace(analysisPerson) || !RecordJson.IsId(analysisRun ?? "") ||
            !DateTimeOffset.TryParse(builder.Configuration["BusinessAnalysis:Cutoff"], System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var cutoff))
            throw new ArgumentException("BusinessAnalysis__PersonId / RunId / Cutoff are required");
        var analysisActor = await host.Services.GetRequiredService<AuthorityProvider>().PersonAsync(tenant,analysisPerson,ct) ?? throw new DomainException(403,"FORBIDDEN");
        var analysis = await host.Services.GetRequiredService<BusinessAnalysisService>().StartAsync(analysisActor,
            new(analysisRun!, cutoff, BusinessAnalysisLiveRuntime.ConfigVersion(builder.Configuration)), analysisRun!, ct);
        Console.WriteLine($"Analysis run={analysis.Text("runId")} status={analysis.Text("status")} mode={analysis.Text("processingMode")}");
        break;
    case "--inspect-business-analysis-recovery":
    case "--recover-business-analysis":
        var recoverySelector = BusinessAnalysisCommands.RecoveryActor(builder.Configuration, builder.Environment.IsDevelopment(), tenant);
        var recoveryActor = await host.Services.GetRequiredService<AuthorityProvider>().RequireAsync(recoverySelector,ct);
        if (!recoveryActor.HasRole("operator") || !recoveryActor.HasRole("analyst")) throw new DomainException(403,"FORBIDDEN");
        var recovery = host.Services.GetRequiredService<BusinessAnalysisRecovery>();
        if (command == "--inspect-business-analysis-recovery")
        {
            var inspected = await recovery.InspectAsync(recoveryActor, builder.Configuration["Recovery:OwnerPrincipalId"]!,
                builder.Configuration["Recovery:RunId"]!, ct);
            Console.WriteLine(inspected.ToJsonString());
        }
        else
        {
            var recovered = await recovery.RecoverAsync(recoveryActor, BusinessAnalysisCommands.RecoveryRequest(builder.Configuration), ct);
            Console.WriteLine(recovered.ToJsonString());
        }
        break;
    case "--chat-smoke":
        if (!await ChatSmoke.RunAsync(builder.Configuration, host.Services.GetRequiredService<IdentityResolver>(),
            host.Services.GetRequiredService<IPrimaryRepository>(), host.Services.GetRequiredService<ConversationService>(),
            host.Services.GetRequiredService<ChatAssistanceService>(), host.Services.GetRequiredService<IIngestionQueue>(),
            host.Services.GetRequiredService<IProjectionRepository>(), host.Services.GetRequiredService<IIngestionBlobs>(), ct)) Environment.ExitCode = 1;
        break;
    case "--publish-knowledge":
        var publicationSessions = builder.Configuration.GetSection("Recovery:ConversationIds").Get<string[]>() ?? [];
        if (publicationSessions.Length == 0) throw new ArgumentException("Recovery__ConversationIds required");
        foreach (var sid in publicationSessions)
            Console.WriteLine($"Recovered: {await host.Services.GetRequiredService<KnowledgeService>().RecoverAsync(tenant, sid, ct)}");
        break;
    case "--ai-smoke":
        if (!await AiSmoke.RunAsync(builder.Configuration, host.Services.GetRequiredService<IdentityResolver>(),
            host.Services.GetRequiredService<IPrimaryRepository>(), host.Services.GetRequiredService<IDecisionProvider>(),
            host.Services.GetRequiredService<ITextStructurer>(), host.Services.GetRequiredService<IReranker>(),
            host.Services.GetRequiredService<IProjectionRepository>(), ct)) Environment.ExitCode = 1;
        break;
    case "--recover-ai-slot":
        var reservationId = builder.Configuration["Recovery:AiReservationId"];
        if (string.IsNullOrWhiteSpace(reservationId)) throw new ArgumentException("Recovery__AiReservationId required");
        await host.Services.GetRequiredService<AiLedger>().RecoverSlotAsync(tenant, reservationId,
            builder.Configuration["Recovery:ProcessesStopped"] == "true", ct,
            new(builder.Configuration["Recovery:ApiStopped"] == "true", builder.Configuration["Recovery:WorkerStopped"] == "true",
                builder.Configuration["Recovery:ProvidersStopped"] == "true", builder.Configuration["Recovery:ApprovalReference"] ?? "",
                builder.Configuration["Recovery:StopEvidenceReference"] ?? "", builder.Configuration["Recovery:StopEvidenceSha256"] ?? ""));
        break;
    case "--seed-demo":
        await host.Services.GetRequiredService<ICatalog>().SeedDemoAsync(tenant, ct); break;
    case "--once":
        await host.Services.GetRequiredService<IngestionProcessor>().RunOnceAsync(ct,
            window => timeout.CancelAfter(window + commandTimeout)); break;
    case "--reconcile":
        Console.WriteLine($"Notified: {await host.Services.GetRequiredService<JobNotifications>().ReconcileAsync(tenant, ct)}"); break;
    case "--jobs":
        string? cursor = null;
        do
        {
            var page = await host.Services.GetRequiredService<IPrimaryRepository>().QueryAsync(RecordPartition.Catalog(tenant), "job", null, null, 100, cursor, ct);
            foreach (var row in page.Items.Where(x => x.Value.Text("jobType") is "ingestion" or "enrichment" or "projection"))
                Console.WriteLine($"{row.Value.Text("id")} {row.Value.Text("jobType")} {row.Value.Text("status")} attempt={row.Value.Number("attempt")} code={row.Value.Text("lastErrorCode")} notification={row.Value.Text("notificationState")}");
            cursor = page.ContinuationToken;
        } while (cursor is not null);
        break;
    case "--cleanup-staging":
        if (builder.Configuration["Cleanup:ProcessesStopped"] != "true") throw new InvalidOperationException("API/Worker停止確認に Cleanup__ProcessesStopped=true が必要です。");
        var cleanup = new StagingCleanup(host.Services.GetRequiredService<IPrimaryRepository>(), host.Services.GetRequiredService<IIngestionBlobs>(), TimeProvider.System);
        var apply = builder.Configuration["Cleanup:Apply"] == "true";
        var keys = builder.Configuration.GetSection("Cleanup:Keys").Get<string[]>() ?? [];
        foreach (var key in await cleanup.RunAsync(tenant, apply, keys, ct)) Console.WriteLine($"{(apply ? "deleted" : "candidate")}: {key}");
        break;
    case "--recover-fence":
        var etag = builder.Configuration["Recovery:FenceETag"];
        if (builder.Configuration["Recovery:ProcessesStopped"] != "true" || string.IsNullOrWhiteSpace(etag))
            throw new InvalidOperationException("API/Worker停止確認後に Recovery__ProcessesStopped=true と Recovery__FenceETag を設定してください。");
        var sessions = builder.Configuration.GetSection("Recovery:ConversationIds").Get<string[]>() ?? [];
        await new FenceRecovery(host.Services.GetRequiredService<IRecordStore>()).RecoverAsync(tenant, etag, sessions, ct); break;
}
