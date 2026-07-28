using Newtonsoft.Json;

namespace Migrator;

public class AppConfig
{
    public string Namespace { get; init; } = "";

    /// <summary>
    /// Full Authorization header value Hexium expects, e.g. "Bearer &lt;token&gt;" - the raw key
    /// from Hexium's account page needs that scheme prefix added, or every upload 401s.
    /// </summary>
    public string HexiumAuthorization { get; set; } = "";

    public string DownloadDirectory { get; set; } = "downloads";
    public string StateFile { get; set; } = "migration-state.json";

    public Dictionary<string, string> CommunityMapOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> SkipThunderstoreCommunities { get; set; } = [];

    /// <summary>
    /// Restricts discovery to just these Thunderstore communities instead of every community your
    /// mods are in - skips the expensive per-community package-list fetch for the rest, not just
    /// a plan filter after the fact. Override per-run with --communities id1,id2.
    /// </summary>
    public List<string> OnlyThunderstoreCommunities { get; set; } = [];

    public List<string> OnlyModNames { get; set; } = [];

    /// <summary>
    /// Extra Hexium communities to additionally upload a mod to, on top of whatever it's
    /// auto-matched to from Thunderstore (mod name -> extra Hexium community identifiers).
    /// </summary>
    public Dictionary<string, List<string>> ExtraModCommunities { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Default true: full version history can take hours to upload under Hexium's rate limits, so only the newest version migrates unless --all-versions is passed.</summary>
    public bool LatestVersionsOnly { get; set; } = true;

    public bool SkipModpacks { get; set; } = false;
    public bool SkipNsfw { get; set; } = false;

    /// <summary>Default false, matching Thunderstore's own convention of hiding deprecated packages.</summary>
    public bool IncludeDeprecated { get; set; } = false;

    public static string NormalizeAuthorization(string token)
    {
        token = token.Trim();
        return string.IsNullOrEmpty(token) || token.Contains(' ') ? token : $"Bearer {token}";
    }

    public static AppConfig Load(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Config file not found: {path}. Copy appsettings_example.json to appsettings.json and fill it in.");

        string json = File.ReadAllText(path);
        AppConfig? config = JsonConvert.DeserializeObject<AppConfig>(json);
        if (config is null)
            throw new InvalidDataException($"Could not parse config file: {path}");

        if (string.IsNullOrWhiteSpace(config.Namespace))
            throw new InvalidDataException("Config: Namespace must be set.");

        config.HexiumAuthorization = NormalizeAuthorization(config.HexiumAuthorization);

        return config;
    }
}