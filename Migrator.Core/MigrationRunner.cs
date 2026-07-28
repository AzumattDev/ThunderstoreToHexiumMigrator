using System.Collections.Concurrent;

namespace Migrator;

public record PlanItem(DiscoveredMod Mod, VersionInfo Version, List<string> TargetCommunities, ItemStatus Status);

/// <summary>Options controlling what BuildPlanAsync includes, mirroring the CLI's --flags.</summary>
public class PlanOptions
{
    public bool LatestOnly { get; set; } = true;
    public bool SkipModpacks { get; set; }
    public bool SkipNsfw { get; set; }

    /// <summary>If true, mods marked deprecated on Thunderstore are migrated like any other mod instead of being skipped. Default false matches Thunderstore's own convention of hiding deprecated packages.</summary>
    public bool IncludeDeprecated { get; set; }

    public List<string> OnlyCommunities { get; set; } = [];

    /// <summary>If non-empty, restricts the plan to only these mod names (case-insensitive). Empty means no restriction.</summary>
    public List<string> OnlyModNames { get; set; } = [];

    /// <summary>
    /// Extra Hexium community identifiers to upload each mod to, on top of whatever it's
    /// auto-matched to from its Thunderstore communities (mod name -> extra Hexium community
    /// identifiers, case-insensitive keys). Lets a mod be cross-posted into a Hexium community it
    /// was never listed under on Thunderstore.
    /// </summary>
    public Dictionary<string, List<string>> ExtraModCommunities { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public int? Limit { get; set; }
}

public class MigrationPlanResult
{
    public List<PlanItem> Items { get; set; } = [];
    public int ToMigrate { get; set; }
    public int AlreadyOnHexium { get; set; }
    public int Unmapped { get; set; }
    public int Deprecated { get; set; }
    public int NotLatest { get; set; }
    public int Modpacks { get; set; }
    public int Nsfw { get; set; }
    public List<string> UnmappedCommunityWarnings { get; set; } = [];
}

/// <summary>One Thunderstore community the user's mods are in, paired with its (possibly auto-matched) Hexium counterpart, for UI community pickers.</summary>
public class CommunityMapping
{
    public string TsIdentifier { get; set; } = "";
    public string TsName { get; set; } = "";
    public string? HexIdentifier { get; set; }
    public string? HexName { get; set; }
    public int ModCount { get; set; }
}

/// <summary>One discovered mod, for UI mod pickers/previews - available right after discovery, no plan build required.</summary>
public class ModSummary
{
    public string Name { get; set; } = "";
    public List<string> Communities { get; set; } = [];
    public int VersionCount { get; set; }
    public bool IsDeprecated { get; set; }
    public bool IsModpack { get; set; }
    public bool IsNsfw { get; set; }
}

public class CommunityDiscoveryResult
{
    public List<CommunityMapping> Mappings { get; set; } = [];
    public List<CommunityInfo> AllHexiumCommunities { get; set; } = [];
    public List<ModSummary> Mods { get; set; } = [];
}

/// <summary>One progress update during ExecuteAsync - a download/upload phase for one mod version.</summary>
public record UploadProgressEvent(string ModName, string Version, string Phase, string? Message, bool IsError);

public class ExecuteSummary
{
    public int Uploaded { get; set; }
    public int Failed { get; set; }
    public int SkippedResumed { get; set; }
}

/// <summary>
/// Core migration logic shared by the CLI and the WPF UI: community discovery, plan building, and
/// the download/upload execution loop (with Hexium's server-side rate limits paced client-side).
/// Callers get progress via IProgress&lt;T&gt; instead of direct console output, so both front ends
/// can render the same underlying work.
/// </summary>
public class MigrationRunner : IDisposable
{
    private readonly ModRepositoryClient _thunderstore = new("Thunderstore", "https://thunderstore.io/");

    // Cached and reused (keyed by authorization) rather than recreated on every call, since each
    // ModRepositoryClient owns its own HttpClient - callers like the WPF UI invoke Hexium(config)
    // repeatedly across many Discover/Dry Run/Execute clicks in one long-lived process, and
    // recreating the client each time would leak a socket-holding HttpClient per call.
    private ModRepositoryClient? _hexiumCache;
    private string? _hexiumCacheAuth;

    private ModRepositoryClient Hexium(AppConfig config)
    {
        if (_hexiumCache is not null && _hexiumCacheAuth == config.HexiumAuthorization)
            return _hexiumCache;

        _hexiumCache?.Dispose();
        _hexiumCacheAuth = config.HexiumAuthorization;
        return _hexiumCache = new ModRepositoryClient("Hexium", "https://hexium.gg/", config.HexiumAuthorization);
    }

    public void Dispose()
    {
        _thunderstore.Dispose();
        _hexiumCache?.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Discovers every Thunderstore community the user's mods are in (unrestricted - this is what
    /// populates a "pick your communities" UI), each paired with its auto-matched Hexium community
    /// (via CommunityMapOverrides, then identifier, then display name) if one exists.
    /// </summary>
    public async Task<CommunityDiscoveryResult> DiscoverCommunitiesAsync(AppConfig config, IProgress<string>? log = null)
    {
        ModRepositoryClient hexium = Hexium(config);

        log?.Report("Discovering your mods on Thunderstore (scanning all communities)...");
        Dictionary<string, DiscoveredMod> tsMods = await _thunderstore.DiscoverOwnedModsAsync(config.Namespace, config.SkipThunderstoreCommunities);
        log?.Report($"  Found {tsMods.Count} mod(s) on Thunderstore.");

        log?.Report("Fetching community lists from both hosts...");
        List<CommunityInfo> tsCommunities = await _thunderstore.GetCommunitiesAsync();
        List<CommunityInfo> hexCommunities = await hexium.GetCommunitiesAsync();
        Dictionary<string, string?> communityMap = BuildCommunityMap(tsCommunities, hexCommunities, config.CommunityMapOverrides);

        Dictionary<string, CommunityInfo> tsById = tsCommunities.ToDictionary(c => c.identifier, c => c, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, CommunityInfo> hexById = hexCommunities.ToDictionary(c => c.identifier, c => c, StringComparer.OrdinalIgnoreCase);

        Dictionary<string, int> modCountByCommunity = new(StringComparer.OrdinalIgnoreCase);
        foreach (DiscoveredMod mod in tsMods.Values)
        foreach (string c in mod.CommunityIdentifiers)
            modCountByCommunity[c] = modCountByCommunity.GetValueOrDefault(c) + 1;

        List<CommunityMapping> mappings = modCountByCommunity.Keys
            .OrderByDescending(c => modCountByCommunity[c])
            .Select(c =>
            {
                string? hexId = communityMap.GetValueOrDefault(c);
                return new CommunityMapping
                {
                    TsIdentifier = c,
                    TsName = tsById.TryGetValue(c, out CommunityInfo? tsInfo) ? tsInfo.name : c,
                    HexIdentifier = hexId,
                    HexName = hexId is not null && hexById.TryGetValue(hexId, out CommunityInfo? hexInfo) ? hexInfo.name : hexId,
                    ModCount = modCountByCommunity[c],
                };
            })
            .ToList();

        List<ModSummary> mods = tsMods.Values
            .OrderBy(m => m.Name)
            .Select(m => new ModSummary
            {
                Name = m.Name,
                Communities = m.CommunityIdentifiers.OrderBy(c => c).ToList(),
                VersionCount = m.VersionsByNumber.Count,
                IsDeprecated = m.ListingsByCommunity.Values.Any(l => l.is_deprecated),
                IsModpack = m.Categories.Any(c => c.Equals("Modpacks", StringComparison.OrdinalIgnoreCase)),
                IsNsfw = m.HasNsfwContent,
            })
            .ToList();

        return new CommunityDiscoveryResult { Mappings = mappings, AllHexiumCommunities = hexCommunities, Mods = mods };
    }

    public async Task<MigrationPlanResult> BuildPlanAsync(AppConfig config, PlanOptions options, IProgress<string>? log = null, string planCsvPath = "migration-plan.csv")
    {
        ModRepositoryClient hexium = Hexium(config);

        log?.Report(options.OnlyCommunities.Count > 0
            ? $"Discovering your mods on Thunderstore (restricted to {options.OnlyCommunities.Count} community/communities)..."
            : "Discovering your mods on Thunderstore (scanning all communities)...");
        Dictionary<string, DiscoveredMod> tsMods = await _thunderstore.DiscoverOwnedModsAsync(config.Namespace, config.SkipThunderstoreCommunities, options.OnlyCommunities);
        log?.Report($"  Found {tsMods.Count} mod(s) on Thunderstore, {tsMods.Values.Sum(m => m.VersionsByNumber.Count)} version(s) total.");

        if (tsMods.Count == 0 && options.OnlyCommunities.Count > 0)
            log?.Report("  Warning: none of your mods matched the requested community filter. Check the community identifiers (Thunderstore's, not Hexium's) and try again.");

        log?.Report("Fetching community lists to build a Thunderstore -> Hexium community map...");
        List<CommunityInfo> tsCommunities = await _thunderstore.GetCommunitiesAsync();
        List<CommunityInfo> hexCommunities = await hexium.GetCommunitiesAsync();
        Dictionary<string, string?> communityMap = BuildCommunityMap(tsCommunities, hexCommunities, config.CommunityMapOverrides);

        // Only the Hexium communities a mod could actually land in (auto-matched or manually
        // assigned as an extra) are relevant - restricting to just those, the same way Thunderstore
        // discovery is already restricted, avoids scanning Hexium communities you don't touch at all.
        List<string> relevantHexCommunities = communityMap.Values
            .Where(v => v is not null)
            .Concat(options.ExtraModCommunities.Values.SelectMany(v => v))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        log?.Report($"Discovering your existing mods on Hexium (restricted to {relevantHexCommunities.Count} community/communities)...");
        Dictionary<string, DiscoveredMod> hexMods = await hexium.DiscoverOwnedModsAsync(config.Namespace, onlyCommunities: relevantHexCommunities);
        log?.Report($"  Found {hexMods.Count} mod(s) already on Hexium, {hexMods.Values.Sum(m => m.VersionsByNumber.Count)} version(s) total.");

        HashSet<string> relevantCommunityIds = tsMods.Values.SelectMany(m => m.CommunityIdentifiers).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> unmappedCommunities = communityMap
            .Where(kv => kv.Value is null && relevantCommunityIds.Contains(kv.Key))
            .Select(kv => kv.Key)
            .ToList();
        if (unmappedCommunities.Count > 0)
        {
            log?.Report($"  Warning: {unmappedCommunities.Count} Thunderstore community identifier(s) have no Hexium match and will be skipped:");
            foreach (string c in unmappedCommunities) log?.Report($"    - {c}");
            log?.Report("  Add an entry to CommunityMapOverrides in appsettings.json to fix any of these.");
        }

        HashSet<string>? onlyModNames = options.OnlyModNames.Count > 0
            ? new HashSet<string>(options.OnlyModNames, StringComparer.OrdinalIgnoreCase)
            : null;

        List<PlanItem> plan = [];
        foreach (DiscoveredMod mod in tsMods.Values.OrderBy(m => m.Name))
        {
            if (onlyModNames is not null && !onlyModNames.Contains(mod.Name))
                continue;

            hexMods.TryGetValue(mod.Name, out DiscoveredMod? hexMod);

            if (!options.IncludeDeprecated && mod.ListingsByCommunity.Values.Any(l => l.is_deprecated))
            {
                foreach (VersionInfo version in mod.VersionsByNumber.Values.OrderBy(v => v.date_created))
                    plan.Add(new PlanItem(mod, version, [], ItemStatus.SkippedDeprecated));
                continue;
            }

            if (options.SkipModpacks && mod.Categories.Any(c => c.Equals("Modpacks", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (VersionInfo version in mod.VersionsByNumber.Values.OrderBy(v => v.date_created))
                    plan.Add(new PlanItem(mod, version, [], ItemStatus.SkippedModpack));
                continue;
            }

            if (options.SkipNsfw && mod.HasNsfwContent)
            {
                foreach (VersionInfo version in mod.VersionsByNumber.Values.OrderBy(v => v.date_created))
                    plan.Add(new PlanItem(mod, version, [], ItemStatus.SkippedNsfw));
                continue;
            }

            List<VersionInfo> orderedVersions = mod.VersionsByNumber.Values.OrderBy(v => v.date_created).ToList();
            if (options.LatestOnly)
            {
                foreach (VersionInfo older in orderedVersions.SkipLast(1))
                    plan.Add(new PlanItem(mod, older, [], ItemStatus.SkippedNotLatest));
                orderedVersions = orderedVersions.TakeLast(1).ToList();
            }

            options.ExtraModCommunities.TryGetValue(mod.Name, out List<string>? extraHexCommunities);

            foreach (VersionInfo version in orderedVersions)
            {
                List<string> tsCommunitiesForVersion = mod.ListingsByCommunity
                    .Where(kv => kv.Value.versions.Any(v => v.version_number == version.version_number))
                    .Select(kv => kv.Key)
                    .ToList();

                // Auto-matched from Thunderstore communities, plus any manually-assigned extra
                // Hexium communities for this mod (cross-posting into a community it was never
                // listed under on Thunderstore) - additive, never replaces the auto-matched set.
                List<string> candidateHexCommunities = tsCommunitiesForVersion
                    .Select(tsC => communityMap.GetValueOrDefault(tsC))
                    .Where(hexC => hexC is not null)
                    .Concat(extraHexCommunities ?? [])
                    .Cast<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                List<string> targetHexCommunities = [];
                foreach (string hexC in candidateHexCommunities)
                {
                    bool alreadyThere = hexMod is not null
                                        && hexMod.ListingsByCommunity.TryGetValue(hexC, out PackageInfo? existingListing)
                                        && existingListing.versions.Any(v => v.version_number == version.version_number);

                    if (!alreadyThere) targetHexCommunities.Add(hexC);
                }

                if (targetHexCommunities.Count == 0)
                {
                    plan.Add(new PlanItem(mod, version, [], candidateHexCommunities.Count == 0 ? ItemStatus.SkippedUnmapped : ItemStatus.SkippedAlreadyOnHexium));
                }
                else
                {
                    plan.Add(new PlanItem(mod, version, targetHexCommunities, ItemStatus.Pending));
                }
            }
        }

        if (options.Limit.HasValue)
            plan = plan.Where(p => p.Status == ItemStatus.Pending).Take(options.Limit.Value)
                .Concat(plan.Where(p => p.Status != ItemStatus.Pending)).ToList();

        MigrationPlanResult result = new()
        {
            Items = plan,
            ToMigrate = plan.Count(p => p.Status == ItemStatus.Pending),
            AlreadyOnHexium = plan.Count(p => p.Status == ItemStatus.SkippedAlreadyOnHexium),
            Unmapped = plan.Count(p => p.Status == ItemStatus.SkippedUnmapped),
            Deprecated = plan.Count(p => p.Status == ItemStatus.SkippedDeprecated),
            NotLatest = plan.Count(p => p.Status == ItemStatus.SkippedNotLatest),
            Modpacks = plan.Count(p => p.Status == ItemStatus.SkippedModpack),
            Nsfw = plan.Count(p => p.Status == ItemStatus.SkippedNsfw),
            UnmappedCommunityWarnings = unmappedCommunities,
        };

        WritePlanReport(plan, planCsvPath);
        return result;
    }

    /// <summary>
    /// Downloads + uploads every Pending item in <paramref name="plan"/>, pacing uploads to stay
    /// under Hexium's server-side rate limits (3 uploads of the same mod per rolling 5-minute
    /// window, 10 uploads total per rolling 10-minute window - read from Hexium's own
    /// PackageService.php). Resumable via <paramref name="config"/>'s StateFile: already-uploaded
    /// items are skipped, failures are retried on the next call.
    /// </summary>
    public async Task<ExecuteSummary> ExecuteAsync(AppConfig config, List<PlanItem> plan, IProgress<UploadProgressEvent>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.HexiumAuthorization))
            throw new InvalidOperationException("HexiumAuthorization is not set - cannot upload.");

        // Hexium (like real Thunderstore) resolves the upload target from the request's subdomain
        // (https://{community-slug}.hexium.gg/) - its experimental submit endpoint doesn't read a
        // "communities" field from the body at all. So a version going to N communities needs N
        // full, independent upload+submit cycles, one per subdomain, not one call listing several.
        Dictionary<string, ModRepositoryClient> hexiumClients = new(StringComparer.OrdinalIgnoreCase);

        ModRepositoryClient HexiumFor(string communityIdentifier)
        {
            if (!hexiumClients.TryGetValue(communityIdentifier, out ModRepositoryClient? client))
                hexiumClients[communityIdentifier] = client = new ModRepositoryClient(
                    $"Hexium/{communityIdentifier}", $"https://{communityIdentifier}.hexium.gg/", config.HexiumAuthorization);
            return client;
        }

        Directory.CreateDirectory(config.DownloadDirectory);
        StateStore state = StateStore.Load(config.StateFile);
        ExecuteSummary summary = new();

        Queue<DateTime> globalUploadTimes = new();
        Dictionary<string, Queue<DateTime>> perModUploadTimes = new(StringComparer.OrdinalIgnoreCase);
        TimeSpan perModWindow = TimeSpan.FromMinutes(5);
        const int perModLimit = 3;
        TimeSpan globalWindow = TimeSpan.FromMinutes(10);
        const int globalLimit = 10;

        async Task ThrottleBeforeUploadAsync(string modName)
        {
            if (!perModUploadTimes.TryGetValue(modName, out Queue<DateTime>? modTimes))
                perModUploadTimes[modName] = modTimes = new Queue<DateTime>();

            while (true)
            {
                DateTime now = DateTime.UtcNow;
                while (modTimes.Count > 0 && now - modTimes.Peek() > perModWindow) modTimes.Dequeue();
                while (globalUploadTimes.Count > 0 && now - globalUploadTimes.Peek() > globalWindow) globalUploadTimes.Dequeue();

                TimeSpan wait = TimeSpan.Zero;
                if (modTimes.Count >= perModLimit)
                    wait = (modTimes.Peek() + perModWindow) - now;
                if (globalUploadTimes.Count >= globalLimit)
                {
                    TimeSpan globalWait = (globalUploadTimes.Peek() + globalWindow) - now;
                    if (globalWait > wait) wait = globalWait;
                }

                if (wait <= TimeSpan.Zero) return;

                wait += TimeSpan.FromSeconds(2);
                progress?.Report(new UploadProgressEvent(modName, "", "throttle", $"Pausing {wait.TotalSeconds:0}s to stay under Hexium's upload rate limit...", false));
                await Task.Delay(wait, ct);
            }
        }

        // Downloads from Thunderstore aren't part of Hexium's rate limit, but the main loop below
        // is - it spends most of its time sitting in ThrottleBeforeUploadAsync waiting out Hexium's
        // window. Without prefetching, that wait time is pure dead time; downloads only start once
        // an item's turn comes up. This memoizing helper (keyed by target path, so the background
        // prefetcher and the main loop calling it for the same item share one in-flight download
        // instead of racing) lets a background task work ahead through the queue during those waits,
        // so by the time the main loop reaches an item its zip is usually already cached.
        ConcurrentDictionary<string, Task<string?>> downloadTasks = new();

        Task<string?> DownloadToCacheAsync(string zipPath, string downloadUrl) => downloadTasks.GetOrAdd(zipPath, _ => Task.Run(async () =>
        {
            if (File.Exists(zipPath)) return null;
            Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
            (MemoryStream? data, string? error) = await _thunderstore.DownloadZipAsync(downloadUrl, ct);
            if (data is null) return error ?? "unknown download error";

            string tmpPath = zipPath + ".part";
            await using (FileStream fs = File.Create(tmpPath))
                await data.CopyToAsync(fs, ct);
            File.Move(tmpPath, zipPath, overwrite: true);
            return null;
        }, ct));

        List<PlanItem> pendingItems = plan.Where(p => p.Status == ItemStatus.Pending).ToList();
        _ = Task.Run(async () =>
        {
            using SemaphoreSlim prefetchThrottle = new(3);
            await Task.WhenAll(pendingItems.Select(async item =>
            {
                await prefetchThrottle.WaitAsync(ct);
                try
                {
                    string zipPath = Path.Combine(config.DownloadDirectory, item.Mod.Namespace, item.Mod.Name, $"{item.Version.version_number}.zip");
                    await DownloadToCacheAsync(zipPath, item.Version.download_url);
                }
                catch
                {
                    /* best-effort warm-up only - the main loop below handles and reports real download failures */
                }
                finally
                {
                    prefetchThrottle.Release();
                }
            }));
        }, ct);

        try
        {
        foreach (PlanItem item in pendingItems)
        {
            ct.ThrowIfCancellationRequested();

            string ns = item.Mod.Namespace, name = item.Mod.Name, ver = item.Version.version_number;
            MigrationItemState existing = state.Get(ns, name, ver) ?? new MigrationItemState { Namespace = ns, Name = name, VersionNumber = ver };

            if (existing.Status == ItemStatus.Uploaded)
            {
                progress?.Report(new UploadProgressEvent(name, ver, "skip-resumed", "already uploaded previously", false));
                summary.SkippedResumed++;
                continue;
            }

            string zipPath = Path.Combine(config.DownloadDirectory, ns, name, $"{ver}.zip");
            Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);

            try
            {
                progress?.Report(new UploadProgressEvent(name, ver, "downloading", null, false));
                string? downloadError = await DownloadToCacheAsync(zipPath, item.Version.download_url);
                if (downloadError is not null)
                {
                    progress?.Report(new UploadProgressEvent(name, ver, "download-failed", downloadError, true));
                    existing.Status = ItemStatus.Failed;
                    existing.LastError = $"download: {downloadError}";
                    state.Upsert(existing);
                    summary.Failed++;
                    continue;
                }

                existing.Status = ItemStatus.Downloaded;
                existing.LocalZipPath = zipPath;
                existing.TargetHexiumCommunities = item.TargetCommunities;
                state.Upsert(existing);

                List<string> remainingCommunities = item.TargetCommunities
                    .Where(c => !existing.UploadedCommunities.Contains(c, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                List<string> justFailed = [];

                foreach (string community in remainingCommunities)
                {
                    ct.ThrowIfCancellationRequested();
                    await ThrottleBeforeUploadAsync(name);

                    try
                    {
                        progress?.Report(new UploadProgressEvent(name, ver, "community-uploading", community, false));
                        PackageSubmissionResult result = await HexiumFor(community).UploadAndSubmitAsync(
                            zipPath,
                            authorName: ns,
                            communities: [community],
                            categories: item.Mod.Categories,
                            hasNsfwContent: item.Mod.HasNsfwContent);

                        RecordUpload(name);
                        existing.UploadedCommunities.Add(community);
                        existing.LastError = null;
                        state.Upsert(existing);
                        progress?.Report(new UploadProgressEvent(name, ver, "community-uploaded",
                            $"{community}: {result.package_version?.full_name} {result.package_version?.version_number}", false));
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        RecordUpload(name); // this still counted as an attempt against Hexium's rate limit even though it failed
                        justFailed.Add(community);
                        existing.LastError = $"{community}: {ex.Message}";
                        state.Upsert(existing);
                        progress?.Report(new UploadProgressEvent(name, ver, "community-failed", $"{community}: {ex.Message}", true));
                    }
                }

                if (justFailed.Count == 0)
                {
                    existing.Status = ItemStatus.Uploaded;
                    existing.LastError = null;
                    state.Upsert(existing);
                    progress?.Report(new UploadProgressEvent(name, ver, "uploaded", string.Join(", ", item.TargetCommunities), false));
                    summary.Uploaded++;
                }
                else
                {
                    existing.Status = ItemStatus.Failed;
                    state.Upsert(existing);
                    progress?.Report(new UploadProgressEvent(name, ver, "failed",
                        $"{justFailed.Count} of {item.TargetCommunities.Count} communit{(justFailed.Count == 1 ? "y" : "ies")} failed ({string.Join(", ", justFailed)}) - will retry just those on next run", true));
                    summary.Failed++;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                progress?.Report(new UploadProgressEvent(name, ver, "failed", ex.Message, true));
                existing.Status = ItemStatus.Failed;
                existing.LastError = ex.Message;
                state.Upsert(existing);
                summary.Failed++;
            }
        }
        }
        finally
        {
            foreach (ModRepositoryClient client in hexiumClients.Values) client.Dispose();
        }

        return summary;

        void RecordUpload(string modName)
        {
            DateTime now = DateTime.UtcNow;
            globalUploadTimes.Enqueue(now);
            perModUploadTimes[modName].Enqueue(now);
        }
    }

    public static Dictionary<string, string?> BuildCommunityMap(List<CommunityInfo> tsCommunities, List<CommunityInfo> hexCommunities, Dictionary<string, string> overrides)
    {
        Dictionary<string, string?> map = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, CommunityInfo> hexById = hexCommunities.ToDictionary(c => c.identifier, c => c, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, CommunityInfo> hexByName = hexCommunities
            .GroupBy(c => c.name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (CommunityInfo ts in tsCommunities)
        {
            if (overrides.TryGetValue(ts.identifier, out string? overrideId))
            {
                map[ts.identifier] = overrideId;
            }
            else if (hexById.TryGetValue(ts.identifier, out CommunityInfo? byId))
            {
                map[ts.identifier] = byId.identifier;
            }
            else if (hexByName.TryGetValue(ts.name, out CommunityInfo? byName))
            {
                map[ts.identifier] = byName.identifier;
            }
            else
            {
                map[ts.identifier] = null;
            }
        }

        return map;
    }

    public static void WritePlanReport(List<PlanItem> plan, string path)
    {
        using StreamWriter sw = new(path, append: false);
        sw.WriteLine("mod,version,status,target_hexium_communities");
        foreach (PlanItem item in plan)
            sw.WriteLine($"{item.Mod.Name},{item.Version.version_number},{item.Status},\"{string.Join('|', item.TargetCommunities)}\"");
    }
}