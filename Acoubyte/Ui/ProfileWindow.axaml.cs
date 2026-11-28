using Acoubyte.Storage;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Acoubyte.Ui;

internal sealed partial class ProfileWindow : Window
{
    private readonly ProfileStore store;
    private readonly ProfileStore.Settings current;
    private ProfileStore.Summary active;
    private bool pending;

    public ProfileWindow(ProfileStore store, ProfileStore.Settings current, ProfileStore.Summary active)
    {
        this.store = store;
        this.current = current;
        this.active = active;
        InitializeComponent();
        Refresh(active.Id);
    }

    public ProfileStore.Summary Active => active;

    public ProfileStore.Settings? SelectedSettings { get; private set; }

    private void Refresh(Guid selected)
    {
        var data = store.List();
        ActiveLabel.Text = $"当前配置 · {active.Name}";
        Profiles.ItemsSource = data.Profiles;
        Profiles.SelectedItem = data.Profiles.FirstOrDefault(item => item.Id == selected);
        UpdateActions();
    }

    private void SelectionChanged(object? sender, SelectionChangedEventArgs args) => UpdateActions();

    private void UpdateActions()
    {
        var selected = Profiles.SelectedItem as ProfileStore.Summary;
        LoadButton.IsEnabled = !pending && selected is not null;
        DeleteButton.IsEnabled = !pending && selected is not null && selected.Id != Guid.Empty && selected.Id != active.Id;
    }

    private void LoadClicked(object? sender, RoutedEventArgs args) => Run(() =>
    {
        if (Profiles.SelectedItem is not ProfileStore.Summary selected)
            return;
        SelectedSettings = store.Load(selected.Id, activate: true);
        active = selected;
        Close();
    });

    private void SaveClicked(object? sender, RoutedEventArgs args) => Save(active.Id, active.Name);

    private void SaveNewClicked(object? sender, RoutedEventArgs args) => Save(null, ProfileName.Text ?? "");

    private void Save(Guid? id, string name) => Run(() =>
    {
        var validated = current;
        if (!string.IsNullOrWhiteSpace(current.ExpectedPeer))
            validated = current with { ExpectedPeer = Protocol.PeerProof.NormalizeFingerprint(current.ExpectedPeer) };
        active = store.Save(id, name, validated);
        Refresh(active.Id);
        ProfileName.Clear();
        ShowFeedback($"已保存「{active.Name}」。", true);
    });

    private async void DeleteClicked(object? sender, RoutedEventArgs args)
    {
        if (pending || Profiles.SelectedItem is not ProfileStore.Summary selected)
            return;
        pending = true;
        UpdateActions();
        try
        {
            if (await Confirmation.AskAsync(this, "删除配置", $"删除配置「{selected.Name}」？", "删除"))
                Run(() =>
                {
                    store.Delete(selected.Id);
                    Refresh(active.Id);
                    ShowFeedback($"已删除「{selected.Name}」。", true);
                });
        }
        finally
        {
            pending = false;
            UpdateActions();
        }
    }

    private void CloseClicked(object? sender, RoutedEventArgs args) => Close();

    private void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            ShowFeedback(exception.Message, false);
        }
    }

    private void ShowFeedback(string message, bool success)
    {
        Feedback.Text = message;
        Feedback.Foreground = success ? Brushes.LightGreen : Brushes.LightSalmon;
        Feedback.IsVisible = true;
    }
}
