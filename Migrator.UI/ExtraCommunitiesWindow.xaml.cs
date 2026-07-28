using System.Windows;

namespace Migrator.UI;

public class CheckableCommunity(HexCommunityOption option, bool isChecked) : ObservableObject
{
    private bool _isChecked = isChecked;

    public HexCommunityOption Option { get; } = option;
    public string DisplayName => Option.DisplayName;

    public bool IsChecked
    {
        get => _isChecked;
        set => SetField(ref _isChecked, value);
    }
}

public partial class ExtraCommunitiesWindow : Window
{
    private readonly List<CheckableCommunity> _items;

    public List<HexCommunityOption> SelectedCommunities { get; private set; } = [];

    public ExtraCommunitiesWindow(string modName, List<HexCommunityOption> allCommunities, List<HexCommunityOption> currentlySelected)
    {
        InitializeComponent();
        TitleText.Text = $"Extra communities for \"{modName}\"";

        HashSet<string> selectedIds = currentlySelected
            .Where(o => o.Identifier is not null)
            .Select(o => o.Identifier!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _items = allCommunities
            .Where(o => o.Identifier is not null)
            .OrderBy(o => o.DisplayName)
            .Select(o => new CheckableCommunity(o, selectedIds.Contains(o.Identifier!)))
            .ToList();

        CommunitiesList.ItemsSource = _items;
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedCommunities = _items.Where(i => i.IsChecked).Select(i => i.Option).ToList();
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}