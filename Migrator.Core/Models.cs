using Newtonsoft.Json;

namespace Migrator;

// Shared Thunderstore-compatible v1 shapes (used for both Thunderstore and Hexium)

public class CommunityInfo
{
    public string identifier { get; set; } = "";
    public string name { get; set; } = "";
}

public class CommunityPagination
{
    public string? next_link { get; set; }
    public string? previous_link { get; set; }
}

/// <summary>
/// The community list endpoint uses different pagination shapes on Hexium ({next, previous, results})
/// vs real Thunderstore ({pagination: {next_link, previous_link}, results}), despite both claiming
/// Thunderstore-API compatibility. Support both.
/// </summary>
public class CommunityListResponse
{
    public string? next { get; set; }
    public string? previous { get; set; }
    public CommunityPagination? pagination { get; set; }
    public List<CommunityInfo>? results { get; set; }

    [JsonIgnore]
    public string? NextLink => next ?? pagination?.next_link;
}

public class VersionInfo
{
    public string name { get; set; } = "";
    public string full_name { get; set; } = "";
    public string description { get; set; } = "";
    public string icon { get; set; } = "";
    public string version_number { get; set; } = "";
    public List<string> dependencies { get; set; } = [];
    public List<string> suggestions { get; set; } = [];
    public string download_url { get; set; } = "";
    public int downloads { get; set; }
    public DateTime date_created { get; set; }
    public string website_url { get; set; } = "";
    public bool is_active { get; set; }
    public string uuid4 { get; set; } = "";
}

public class PackageInfo
{
    public string name { get; set; } = "";
    public string full_name { get; set; } = "";
    public string owner { get; set; } = "";
    public string package_url { get; set; } = "";
    public string? donation_link { get; set; }
    public DateTime date_created { get; set; }
    public DateTime date_updated { get; set; }
    public string uuid4 { get; set; } = "";
    public int rating_score { get; set; }
    public bool is_pinned { get; set; }
    public bool is_deprecated { get; set; }
    public bool has_nsfw_content { get; set; }
    public List<string> categories { get; set; } = [];
    public List<VersionInfo> versions { get; set; } = [];
}

/// <summary>A single (namespace, name) mod, aggregated across every community it was found in on one host.</summary>
public class DiscoveredMod
{
    public string Namespace { get; set; } = "";
    public string Name { get; set; } = "";
    public bool HasNsfwContent { get; set; }
    public List<string> Categories { get; set; } = [];

    /// <summary>Community identifier -> package listing seen in that community.</summary>
    public Dictionary<string, PackageInfo> ListingsByCommunity { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Union of every version_number seen for this mod across all communities, newest info wins.</summary>
    public Dictionary<string, VersionInfo> VersionsByNumber { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> CommunityIdentifiers => ListingsByCommunity.Keys;
}

// Cheap discovery sources (avoid scanning every community's full package list)

/// <summary>One line of the NDJSON /api/experimental/package-index/ stream (latest version per mod only).</summary>
public class PackageIndexEntry
{
    [JsonProperty("namespace")]
    public string Namespace { get; set; } = "";
    public string name { get; set; } = "";
    public string version_number { get; set; } = "";
}

public class PackageListingExperimental
{
    public bool has_nsfw_content { get; set; }
    public List<string> categories { get; set; } = [];
    public string community { get; set; } = "";
}

public class PackageExperimental
{
    [JsonProperty("namespace")]
    public string Namespace { get; set; } = "";
    public string name { get; set; } = "";
    public string owner { get; set; } = "";
    public List<PackageListingExperimental> community_listings { get; set; } = [];
}

// Thunderstore experimental upload flow

public class UserMediaInitiateUploadParams
{
    public string filename { get; set; } = "";
    public long file_size_bytes { get; set; }
}

public class UserMedia
{
    public string uuid { get; set; } = "";
    public string filename { get; set; } = "";
    public long size { get; set; }
    public string? status { get; set; }
}

public class UploadPartUrl
{
    public int part_number { get; set; }
    public string url { get; set; } = "";
    public long offset { get; set; }
    public long length { get; set; }
}

public class UserMediaInitiateUploadResponse
{
    public UserMedia user_media { get; set; } = new();
    public List<UploadPartUrl> upload_urls { get; set; } = [];
}

public class CompletedPart
{
    public string ETag { get; set; } = "";
    public int PartNumber { get; set; }
}

public class UserMediaFinishUploadParams
{
    public List<CompletedPart> parts { get; set; } = [];
}

public class PackageSubmissionMetadata
{
    public string author_name { get; set; } = "";
    public List<string> categories { get; set; } = [];
    public List<string> communities { get; set; } = [];
    public bool has_nsfw_content { get; set; }
    public string upload_uuid { get; set; } = "";
    public Dictionary<string, List<string>>? community_categories { get; set; }
}

public class PackageSubmissionResult
{
    public VersionInfo? package_version { get; set; }
    public List<object>? available_communities { get; set; }
}
