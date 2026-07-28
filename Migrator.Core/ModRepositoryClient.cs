using System.Net;
using System.Net.Http.Headers;
using Newtonsoft.Json;

namespace Migrator;

/// <summary>
/// Client for a single Thunderstore-compatible mod repository host (works for both
/// thunderstore.io and hexium.gg, since Hexium mirrors the Thunderstore v1/experimental API shape).
/// </summary>
public class ModRepositoryClient : IDisposable
{
    public string HostName { get; }
    public string BaseUrl { get; }
    private readonly HttpClient _client;

    /// <summary>
    /// Bare client with no default headers, used only for PUTting to the presigned upload-part
    /// URLs returned by initiate-upload. Those URLs carry their own auth (e.g. an S3 signature in
    /// the query string) - attaching our own Authorization header on top can break signature
    /// validation, so this client must never get one.
    /// </summary>
    private readonly HttpClient _uploadClient;

    public ModRepositoryClient(string hostName, string baseUrl, string? authorizationHeader = null)
    {
        HostName = hostName;
        BaseUrl = baseUrl.TrimEnd('/') + "/";
        // The package-index endpoint 302-redirects to a gzip-compressed static file without
        // always setting Content-Encoding in a way HttpClient auto-detects, so decompress explicitly.
        HttpClientHandler handler = new() { AutomaticDecompression = DecompressionMethods.All };
        _client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
        _client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ThunderstoreToHexiumMigrator", "1.0"));
        if (!string.IsNullOrWhiteSpace(authorizationHeader))
            _client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", authorizationHeader);

        _uploadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        _uploadClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ThunderstoreToHexiumMigrator", "1.0"));
    }

    public void Dispose()
    {
        _client.Dispose();
        _uploadClient.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>GET with retry/backoff on HTTP 429, honoring a Retry-After header when the server sends one.</summary>
    private async Task<HttpResponseMessage> GetWithRetryAsync(string url, int maxAttempts = 5)
    {
        TimeSpan delay = TimeSpan.FromSeconds(1);
        for (int attempt = 1; ; ++attempt)
        {
            HttpResponseMessage res = await _client.GetAsync(url);
            if ((int)res.StatusCode != 429 || attempt >= maxAttempts)
                return res;

            TimeSpan wait = res.Headers.RetryAfter?.Delta ?? delay;
            Console.WriteLine($"  [{HostName}] Rate limited (429), retrying in {wait.TotalSeconds:0.#}s...");
            await Task.Delay(wait);
            delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
        }
    }

    public async Task<List<CommunityInfo>> GetCommunitiesAsync()
    {
        List<CommunityInfo> communities = [];
        string? url = $"{BaseUrl}api/experimental/community/";

        for (int page = 0; url != null && page < 200; ++page)
        {
            HttpResponseMessage res = await GetWithRetryAsync(url);
            if (!res.IsSuccessStatusCode)
                throw new Exception($"[{HostName}] Failed to list communities: HTTP {(int)res.StatusCode}");

            string json = await res.Content.ReadAsStringAsync();
            CommunityListResponse? parsed = JsonConvert.DeserializeObject<CommunityListResponse>(json);
            if (parsed?.results is null) break;

            communities.AddRange(parsed.results.Where(c => !string.IsNullOrWhiteSpace(c.identifier)));
            url = parsed.NextLink;
        }

        return communities;
    }

    /// <summary>Full community-scoped v1 package list, including all versions. Returns [] on failure (community may not exist on this host).</summary>
    public async Task<List<PackageInfo>> GetCommunityPackagesAsync(string communityIdentifier)
    {
        string url = $"{BaseUrl}c/{Uri.EscapeDataString(communityIdentifier)}/api/v1/package/";
        HttpResponseMessage res = await GetWithRetryAsync(url);
        if (!res.IsSuccessStatusCode)
        {
            Console.WriteLine($"  [{HostName}] Warning: could not fetch package list for community '{communityIdentifier}': HTTP {(int)res.StatusCode}");
            return [];
        }

        string json = await res.Content.ReadAsStringAsync();
        return JsonConvert.DeserializeObject<List<PackageInfo>>(json) ?? [];
    }

/// <summary>Streams the NDJSON /api/experimental/package-index/ (one line per mod, latest version only).</summary>
    public async IAsyncEnumerable<PackageIndexEntry> StreamPackageIndexAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        using HttpRequestMessage req = new(HttpMethod.Get, $"{BaseUrl}api/experimental/package-index/");
        using HttpResponseMessage res = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();

        await using Stream stream = await res.Content.ReadAsStreamAsync(ct);
        using StreamReader reader = new(stream);

        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            PackageIndexEntry? entry = null;
            try { entry = JsonConvert.DeserializeObject<PackageIndexEntry>(line); }
            catch { /* skip malformed line */ }

            if (entry is not null) yield return entry;
        }
    }

    public async Task<PackageExperimental?> GetPackageDetailAsync(string namespaceName, string name)
    {
        HttpResponseMessage res = await GetWithRetryAsync($"{BaseUrl}api/experimental/package/{Uri.EscapeDataString(namespaceName)}/{Uri.EscapeDataString(name)}/");
        if (!res.IsSuccessStatusCode) return null;
        string json = await res.Content.ReadAsStringAsync();
        return JsonConvert.DeserializeObject<PackageExperimental>(json);
    }

    /// <summary>
    /// Discovers every mod owned by <paramref name="ownerNamespace"/> on this host, with full version
    /// history. Cheap: streams the sitewide package index to find which mods are owned by this
    /// namespace, looks up each one's community listings, then only fetches the full (versioned)
    /// community package list for the small set of communities actually involved - instead of
    /// scanning every community on the host (some of which are hundreds of MB of JSON).
    /// <paramref name="onlyCommunities"/>, if given, narrows that set further before any
    /// per-community fetch happens - the main cost saved when most of a user's communities aren't
    /// relevant to a given run.
    /// </summary>
    public async Task<Dictionary<string, DiscoveredMod>> DiscoverOwnedModsAsync(
        string ownerNamespace,
        IReadOnlyCollection<string>? skipCommunities = null,
        IReadOnlyCollection<string>? onlyCommunities = null)
    {
        HashSet<string> skip = new(skipCommunities ?? [], StringComparer.OrdinalIgnoreCase);
        HashSet<string>? only = onlyCommunities is { Count: > 0 }
            ? new HashSet<string>(onlyCommunities, StringComparer.OrdinalIgnoreCase)
            : null;

        HashSet<string> ownedNames = new(StringComparer.OrdinalIgnoreCase);
        await foreach (PackageIndexEntry entry in StreamPackageIndexAsync())
        {
            if (string.Equals(entry.Namespace, ownerNamespace, StringComparison.OrdinalIgnoreCase))
                ownedNames.Add(entry.name);
        }

        if (ownedNames.Count == 0) return new Dictionary<string, DiscoveredMod>(StringComparer.OrdinalIgnoreCase);

        // namespace/name -> set of community identifiers it's listed in
        Dictionary<string, HashSet<string>> communitiesByName = new(StringComparer.OrdinalIgnoreCase);
        using (SemaphoreSlim detailThrottle = new(8))
        {
            List<Task> detailTasks = ownedNames.Select(name => Task.Run(async () =>
            {
                await detailThrottle.WaitAsync();
                try
                {
                    PackageExperimental? detail = await GetPackageDetailAsync(ownerNamespace, name);
                    if (detail is null) return;

                    HashSet<string> communities = detail.community_listings
                        .Select(l => l.community)
                        .Where(c => !string.IsNullOrWhiteSpace(c) && !skip.Contains(c) && (only is null || only.Contains(c)))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    lock (communitiesByName) communitiesByName[name] = communities;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  [{HostName}] Error fetching package detail for '{name}': {ex.Message}");
                }
                finally
                {
                    detailThrottle.Release();
                }
            })).ToList();
            await Task.WhenAll(detailTasks);
        }

        HashSet<string> relevantCommunities = communitiesByName.Values.SelectMany(c => c).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Dictionary<string, DiscoveredMod> mods = new(StringComparer.OrdinalIgnoreCase);
        object modsLock = new();

        using SemaphoreSlim communityThrottle = new(4);
        List<Task> communityTasks = relevantCommunities.Select(communityId => Task.Run(async () =>
        {
            await communityThrottle.WaitAsync();
            try
            {
                List<PackageInfo> packages = await GetCommunityPackagesAsync(communityId);
                foreach (PackageInfo pkg in packages.Where(p =>
                             string.Equals(p.owner, ownerNamespace, StringComparison.OrdinalIgnoreCase) &&
                             ownedNames.Contains(p.name)))
                {
                    lock (modsLock)
                    {
                        if (!mods.TryGetValue(pkg.name, out DiscoveredMod? mod))
                        {
                            mod = new DiscoveredMod { Namespace = pkg.owner, Name = pkg.name };
                            mods[pkg.name] = mod;
                        }

                        mod.HasNsfwContent |= pkg.has_nsfw_content;
                        foreach (string cat in pkg.categories)
                            if (!mod.Categories.Contains(cat)) mod.Categories.Add(cat);

                        mod.ListingsByCommunity[communityId] = pkg;
                        foreach (VersionInfo v in pkg.versions)
                            mod.VersionsByNumber[v.version_number] = v;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [{HostName}] Error scanning community '{communityId}': {ex.Message}");
            }
            finally
            {
                communityThrottle.Release();
            }
        })).ToList();

        await Task.WhenAll(communityTasks);
        return mods;
    }

    public async Task<(MemoryStream? Data, string? Error)> DownloadZipAsync(string downloadUrl, CancellationToken ct = default)
    {
        const int maxAttempts = 3;
        TimeSpan delay = TimeSpan.FromMilliseconds(500);

        for (int attempt = 1; attempt <= maxAttempts; ++attempt)
        {
            try
            {
                using HttpRequestMessage req = new(HttpMethod.Get, downloadUrl);
                using HttpResponseMessage res = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

                if (!res.IsSuccessStatusCode)
                {
                    if ((int)res.StatusCode == 429 && attempt < maxAttempts)
                    {
                        await Task.Delay(delay, ct);
                        delay = TimeSpan.FromMilliseconds(Math.Min(5000, delay.TotalMilliseconds * 2));
                        continue;
                    }
                    return (null, $"HTTP {(int)res.StatusCode}: {res.ReasonPhrase}");
                }

                MemoryStream ms = new();
                await using Stream stream = await res.Content.ReadAsStreamAsync(ct);
                await stream.CopyToAsync(ms, ct);
                ms.Position = 0;
                return (ms, null);
            }
            catch (Exception) when (attempt < maxAttempts)
            {
                await Task.Delay(delay, ct);
                delay = TimeSpan.FromMilliseconds(Math.Min(5000, delay.TotalMilliseconds * 2));
            }
            catch (Exception ex)
            {
                return (null, $"Download failed: {ex.Message}");
            }
        }

        return (null, "Download failed after retries");
    }

    // Upload flow (Thunderstore-compatible S3-style multipart upload)

    public async Task<UserMediaInitiateUploadResponse> InitiateUploadAsync(string filename, long fileSizeBytes)
    {
        UserMediaInitiateUploadParams body = new() { filename = filename, file_size_bytes = fileSizeBytes };
        using StringContent content = new(JsonConvert.SerializeObject(body), System.Text.Encoding.UTF8, "application/json");
        HttpResponseMessage res = await _client.PostAsync($"{BaseUrl}api/experimental/usermedia/initiate-upload/", content);
        string respJson = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
            throw new Exception($"[{HostName}] initiate-upload failed: HTTP {(int)res.StatusCode}: {respJson}");

        return JsonConvert.DeserializeObject<UserMediaInitiateUploadResponse>(respJson)
               ?? throw new Exception($"[{HostName}] initiate-upload returned unparsable response");
    }

    /// <summary>PUTs one byte-range part to its presigned URL and returns the resulting ETag.</summary>
    public async Task<string> UploadPartAsync(UploadPartUrl part, byte[] fileBytes)
    {
        using ByteArrayContent content = new(fileBytes, (int)part.offset, (int)part.length);
        using HttpRequestMessage req = new(HttpMethod.Put, part.url) { Content = content };
        using HttpResponseMessage res = await _uploadClient.SendAsync(req);
        if (!res.IsSuccessStatusCode)
            throw new Exception($"[{HostName}] upload part {part.part_number} failed: HTTP {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync()}");

        string? etag = res.Headers.ETag?.Tag ?? (res.Headers.TryGetValues("ETag", out IEnumerable<string>? vals) ? vals.FirstOrDefault() : null);
        if (string.IsNullOrWhiteSpace(etag))
            throw new Exception($"[{HostName}] upload part {part.part_number} succeeded but no ETag header was returned");

        return etag;
    }

    public async Task<UserMedia> FinishUploadAsync(string uploadUuid, List<CompletedPart> parts)
    {
        UserMediaFinishUploadParams body = new() { parts = parts };
        using StringContent content = new(JsonConvert.SerializeObject(body), System.Text.Encoding.UTF8, "application/json");
        HttpResponseMessage res = await _client.PostAsync($"{BaseUrl}api/experimental/usermedia/{uploadUuid}/finish-upload/", content);
        string respJson = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
            throw new Exception($"[{HostName}] finish-upload failed: HTTP {(int)res.StatusCode}: {respJson}");

        return JsonConvert.DeserializeObject<UserMedia>(respJson) ?? throw new Exception($"[{HostName}] finish-upload returned unparsable response");
    }

    public async Task AbortUploadAsync(string uploadUuid)
    {
        using StringContent content = new("{}", System.Text.Encoding.UTF8, "application/json");
        await _client.PostAsync($"{BaseUrl}api/experimental/usermedia/{uploadUuid}/abort-upload/", content);
    }

    public async Task<PackageSubmissionResult> SubmitPackageAsync(PackageSubmissionMetadata metadata)
    {
        using StringContent content = new(JsonConvert.SerializeObject(metadata), System.Text.Encoding.UTF8, "application/json");
        HttpResponseMessage res = await _client.PostAsync($"{BaseUrl}api/experimental/submission/submit/", content);
        string respJson = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
            throw new Exception($"[{HostName}] submit failed: HTTP {(int)res.StatusCode}: {respJson}");

        return JsonConvert.DeserializeObject<PackageSubmissionResult>(respJson) ?? throw new Exception($"[{HostName}] submit returned unparsable response");
    }

    /// <summary>Full upload+submit for one package zip already on disk.</summary>
    public async Task<PackageSubmissionResult> UploadAndSubmitAsync(
        string filePath,
        string authorName,
        List<string> communities,
        List<string> categories,
        bool hasNsfwContent,
        Dictionary<string, List<string>>? communityCategories = null)
    {
        byte[] fileBytes = await File.ReadAllBytesAsync(filePath);
        string filename = Path.GetFileName(filePath);

        UserMediaInitiateUploadResponse initiate = await InitiateUploadAsync(filename, fileBytes.LongLength);

        List<CompletedPart> completedParts = [];
        try
        {
            foreach (UploadPartUrl part in initiate.upload_urls.OrderBy(p => p.part_number))
            {
                string etag = await UploadPartAsync(part, fileBytes);
                completedParts.Add(new CompletedPart { ETag = etag, PartNumber = part.part_number });
            }

            await FinishUploadAsync(initiate.user_media.uuid, completedParts);
        }
        catch
        {
            await AbortUploadAsync(initiate.user_media.uuid);
            throw;
        }

        PackageSubmissionMetadata metadata = new()
        {
            author_name = authorName,
            communities = communities,
            categories = categories,
            has_nsfw_content = hasNsfwContent,
            upload_uuid = initiate.user_media.uuid,
            community_categories = communityCategories
        };

        return await SubmitPackageAsync(metadata);
    }
}
