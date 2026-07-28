using Newtonsoft.Json;

namespace Migrator;

public enum ItemStatus
{
    Pending,
    Downloaded,
    Uploaded,
    SkippedAlreadyOnHexium,
    SkippedUnmapped,
    SkippedDeprecated,
    SkippedNotLatest,
    SkippedModpack,
    SkippedNsfw,
    Failed
}

public class MigrationItemState
{
    public string Namespace { get; set; } = "";
    public string Name { get; set; } = "";
    public string VersionNumber { get; set; } = "";
    public ItemStatus Status { get; set; } = ItemStatus.Pending;
    public string? LocalZipPath { get; set; }
    public List<string> TargetHexiumCommunities { get; set; } = [];

    /// <summary>
    /// Which of TargetHexiumCommunities have already been successfully submitted. Hexium resolves
    /// the target community from the request's subdomain, not from a field in the submit body, so
    /// each community requires its own full upload+submit cycle - this lets a resumed run skip
    /// communities that already succeeded and retry only the ones that didn't.
    /// </summary>
    public List<string> UploadedCommunities { get; set; } = [];

    public string? LastError { get; set; }
    public DateTime? UpdatedUtc { get; set; }

    [JsonIgnore]
    public string Key => $"{Namespace}/{Name}/{VersionNumber}";
}

/// <summary>Simple JSON-backed progress store so a migration run can be safely stopped and resumed.</summary>
public class StateStore
{
    private readonly string _path;
    private readonly Dictionary<string, MigrationItemState> _items;
    private readonly object _lock = new();

    private StateStore(string path, Dictionary<string, MigrationItemState> items)
    {
        _path = path;
        _items = items;
    }

    public static StateStore Load(string path)
    {
        if (!File.Exists(path))
            return new StateStore(path, new Dictionary<string, MigrationItemState>());

        string json = File.ReadAllText(path);
        List<MigrationItemState>? list = JsonConvert.DeserializeObject<List<MigrationItemState>>(json);
        Dictionary<string, MigrationItemState> dict = (list ?? []).ToDictionary(i => i.Key, i => i);
        return new StateStore(path, dict);
    }

    public MigrationItemState? Get(string ns, string name, string version) =>
        _items.GetValueOrDefault($"{ns}/{name}/{version}");

    public void Upsert(MigrationItemState item)
    {
        lock (_lock)
        {
            item.UpdatedUtc = DateTime.UtcNow;
            _items[item.Key] = item;
            SaveInternal();
        }
    }

    private void SaveInternal()
    {
        string json = JsonConvert.SerializeObject(_items.Values.OrderBy(i => i.Namespace).ThenBy(i => i.Name).ThenBy(i => i.VersionNumber), Formatting.Indented);
        string tmp = _path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, _path, overwrite: true);
    }
}
