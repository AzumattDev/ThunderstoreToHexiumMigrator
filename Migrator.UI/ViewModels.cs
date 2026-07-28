using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Migrator.UI;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    protected void NotifyChanged(string propertyName) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>One row in the "Hexium community" dropdown - includes a synthetic "(none)" option.</summary>
public record HexCommunityOption(string? Identifier, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>One row in the communities picker grid: a Thunderstore community, whether to include it, and which Hexium community it maps to.</summary>
public class CommunityRow : ObservableObject
{
    private bool _include;
    private HexCommunityOption? _selectedHex;

    public required string TsIdentifier { get; init; }
    public required string TsName { get; init; }
    public int ModCount { get; init; }

    public bool Include
    {
        get => _include;
        set => SetField(ref _include, value);
    }

    public HexCommunityOption? SelectedHex
    {
        get => _selectedHex;
        set => SetField(ref _selectedHex, value);
    }
}

/// <summary>One row in the mods picker grid - a preview of a discovered mod, available right after Discover with no dry run needed.</summary>
public class ModRow : ObservableObject
{
    private bool _include = true;
    private List<HexCommunityOption> _extraCommunities = [];

    public required string Name { get; init; }
    public required string Communities { get; init; }
    public required List<string> CommunityIds { get; init; }
    public int VersionCount { get; init; }
    public bool IsDeprecated { get; init; }
    public bool IsModpack { get; init; }
    public bool IsNsfw { get; init; }

    public string Flags => string.Join(", ", new[]
    {
        IsDeprecated ? "Deprecated" : null,
        IsModpack ? "Modpack" : null,
        IsNsfw ? "NSFW" : null,
    }.Where(f => f is not null));

    public bool Include
    {
        get => _include;
        set => SetField(ref _include, value);
    }

    /// <summary>Extra Hexium communities this mod should additionally be uploaded to, on top of whatever it's auto-matched to from Thunderstore. Set via the "Extra Communities" dialog in the Mods grid.</summary>
    public List<HexCommunityOption> ExtraCommunities
    {
        get => _extraCommunities;
        set
        {
            _extraCommunities = value;
            NotifyChanged(nameof(ExtraCommunities));
            NotifyChanged(nameof(ExtraCommunitiesDisplay));
        }
    }

    public string ExtraCommunitiesDisplay => ExtraCommunities.Count == 0
        ? "+ Add"
        : string.Join(", ", ExtraCommunities.Select(o => o.DisplayName));
}

/// <summary>One row in the plan results grid, with a live-updating Status as ExecuteAsync reports progress.</summary>
public class PlanRow(string status) : ObservableObject
{
    private string _status = status;

    public required string ModName { get; init; }
    public required string Version { get; init; }
    public required string TargetCommunities { get; init; }

    public string Status
    {
        get => _status;
        set => SetField(ref _status, value);
    }
}