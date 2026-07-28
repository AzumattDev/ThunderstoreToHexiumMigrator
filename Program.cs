using Migrator;

string configPath = GetArgValue(args, "--config") ?? "appsettings.json";
bool execute = args.Contains("--execute");
string? onlyArg = GetArgValue(args, "--only");
int? limit = int.TryParse(GetArgValue(args, "--limit"), out int l) ? l : null;
string? communitiesArg = GetArgValue(args, "--communities");

AppConfig config;
try
{
    config = AppConfig.Load(configPath);
}
catch (Exception ex)
{
    Console.WriteLine($"Config error: {ex.Message}");
    return 1;
}

bool latestOnly = !args.Contains("--all-versions") && (config.LatestVersionsOnly || args.Contains("--latest-only"));
bool skipModpacks = config.SkipModpacks || args.Contains("--skip-modpacks");
bool skipNsfw = config.SkipNsfw || args.Contains("--skip-nsfw");
bool includeDeprecated = config.IncludeDeprecated || args.Contains("--include-deprecated");

List<string> onlyCommunities = communitiesArg is not null
    ? communitiesArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
    : config.OnlyThunderstoreCommunities;

List<string> onlyMods = onlyArg is not null
    ? onlyArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
    : config.OnlyModNames;

if (!execute && string.IsNullOrWhiteSpace(config.HexiumAuthorization))
    Console.WriteLine("Note: HexiumAuthorization is empty - that's fine for a dry run (--execute would fail on upload).");

Console.WriteLine($"Thunderstore -> Hexium migration for namespace '{config.Namespace}'");
Console.WriteLine(execute ? "Mode: EXECUTE (will download + upload)" : "Mode: DRY RUN (plan only, pass --execute to actually migrate)");
Console.WriteLine(latestOnly
    ? "Scope: LATEST VERSION ONLY per mod (pass --all-versions to migrate full history instead)"
    : "Scope: ALL VERSIONS (full history)");
if (onlyCommunities.Count > 0)
    Console.WriteLine($"Communities: restricted to {string.Join(", ", onlyCommunities)} (pass --communities id1,id2 to change)");
Console.WriteLine();

using MigrationRunner runner = new();
IProgress<string> log = new Progress<string>(Console.WriteLine);

PlanOptions options = new()
{
    LatestOnly = latestOnly,
    SkipModpacks = skipModpacks,
    SkipNsfw = skipNsfw,
    IncludeDeprecated = includeDeprecated,
    OnlyCommunities = onlyCommunities,
    OnlyModNames = onlyMods,
    ExtraModCommunities = config.ExtraModCommunities,
    Limit = limit,
};

MigrationPlanResult plan = await runner.BuildPlanAsync(config, options, log);
Console.WriteLine();

Console.WriteLine("Plan:");
Console.WriteLine($"  {plan.ToMigrate} version(s) to migrate");
Console.WriteLine($"  {plan.AlreadyOnHexium} version(s) already on Hexium (skip)");
Console.WriteLine($"  {plan.Unmapped} version(s) skipped (no mapped Hexium community)");
if (!includeDeprecated)
    Console.WriteLine($"  {plan.Deprecated} version(s) skipped (mod is deprecated on Thunderstore - pass --include-deprecated to migrate them anyway)");
if (latestOnly)
    Console.WriteLine($"  {plan.NotLatest} version(s) skipped (--latest-only: not the newest version)");
if (skipModpacks)
    Console.WriteLine($"  {plan.Modpacks} version(s) skipped (--skip-modpacks: tagged Modpacks)");
if (skipNsfw)
    Console.WriteLine($"  {plan.Nsfw} version(s) skipped (--skip-nsfw: tagged NSFW)");
Console.WriteLine();

foreach (PlanItem item in plan.Items.Where(p => p.Status == ItemStatus.Pending))
    Console.WriteLine($"  [migrate] {item.Mod.Name} {item.Version.version_number} -> {string.Join(", ", item.TargetCommunities)}");

Console.WriteLine();
Console.WriteLine("Full plan written to migration-plan.csv");

if (!execute)
{
    Console.WriteLine();
    Console.WriteLine("Dry run complete. Re-run with --execute to actually download + upload.");
    return 0;
}

if (string.IsNullOrWhiteSpace(config.HexiumAuthorization))
{
    Console.WriteLine("ERROR: HexiumAuthorization is not set in appsettings.json - cannot upload. Aborting.");
    return 1;
}

Console.WriteLine();
Console.WriteLine("Executing migration...");

IProgress<UploadProgressEvent> uploadProgress = new Progress<UploadProgressEvent>(e =>
{
    switch (e.Phase)
    {
        case "downloading":
            Console.WriteLine($"  [{e.ModName} {e.Version}] downloading from Thunderstore...");
            break;
        case "download-failed":
            Console.WriteLine($"    FAILED to download: {e.Message}");
            break;
        case "community-uploading":
            Console.WriteLine($"  [{e.ModName} {e.Version}] uploading to Hexium community '{e.Message}'...");
            break;
        case "community-uploaded":
            Console.WriteLine($"    OK -> {e.Message}");
            break;
        case "community-failed":
            Console.WriteLine($"    FAILED: {e.Message}");
            break;
        case "uploaded":
            Console.WriteLine($"  [{e.ModName} {e.Version}] all communities done: {e.Message}");
            break;
        case "failed":
            Console.WriteLine($"  [{e.ModName} {e.Version}] FAILED: {e.Message}");
            break;
        case "skip-resumed":
            Console.WriteLine($"  [skip-resumed] {e.ModName} {e.Version} already uploaded previously.");
            break;
        case "throttle":
            Console.WriteLine($"  {e.Message}");
            break;
    }
});

await runner.ExecuteAsync(config, plan.Items, uploadProgress);

Console.WriteLine();
Console.WriteLine("Migration run complete. Re-run any time to retry failed items (progress is tracked in " + config.StateFile + ").");
return 0;

// helpers

static string? GetArgValue(string[] a, string name)
{
    int idx = Array.IndexOf(a, name);
    return idx >= 0 && idx + 1 < a.Length ? a[idx + 1] : null;
}
