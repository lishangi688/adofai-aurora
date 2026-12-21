using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Views.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AdofaiModManager.Views.Pages;

public sealed partial class InstancesPage : Page
{
    public sealed class Card(GameInstance item, bool current) : ObservableObject
    {
        public override string ToString() => item.Name;

        public GameInstance Item => item;
        public Visibility Current => current ? Visibility.Visible : Visibility.Collapsed;
        public Visibility Inactive => current ? Visibility.Collapsed : Visibility.Visible;
        private string _status = "正在读取游戏信息…";
        public string Status { get => _status; set => SetProperty(ref _status, value); }
    }

    private static InstanceCatalog Catalog => AppServices.Instances;
    private int _revision;

    public InstancesPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) => ++_revision;
    }

    private async void Refresh()
    {
        var revision = ++_revision;
        var cards = Catalog.Items.Select(i => new Card(i, i == Catalog.Active)).ToArray();
        Cards.ItemsSource = cards;
        Hint.Text = cards.Length == 0 ? "尚未添加实例。请选择已有的游戏目录。" : "每个目录独立管理 Mod、UMM 和启动方式。移除记录会保留所有游戏文件。";
        foreach (var card in cards)
        {
            var path = card.Item.Path;
            var manual = card.Item.GameVersionOverride;
            var status = await Task.Run(() => Describe(path, manual));
            if (revision != _revision) return;
            card.Status = status;
        }
    }

    private static string Describe(string path, string? manual)
    {
        try
        {
            if (!InstanceCatalog.Valid(path)) return "路径无效，请重新定位游戏目录。";
            var version = string.IsNullOrWhiteSpace(manual) ? GameVersionReader.TryRead(path) ?? "未知" : manual + "（手动）";
            var loader = new LoaderService(path);
            var state = loader.Detect();
            var kernel = state.IsInstalled ? new KernelService(loader).GetDeployedVersion() ?? "已安装" : state.IsPartial ? "待修复" : "未安装";
            var count = new ModService(path).Scan(recover: false).Count;
            var mode = GameLaunch.IsSteamInstall(path) ? "Steam" : "本地";
            return $"{mode}  ·  游戏版本 {version}  ·  {count} 个 Mod  ·  UMM {kernel}";
        }
        catch (Exception ex) { return $"读取失败：{ex.Message}"; }
    }

    private static GameInstance Item(object sender) => ((Card)((FrameworkElement)sender).DataContext).Item;

    private bool CanChange()
    {
        if (!AppServices.InstanceBusy) return true;
        Hint.Text = "请等待当前操作完成后再更改实例。";
        return false;
    }

    private async void Add_Click(object sender, RoutedEventArgs e) => await ChooseAsync(null);
    private async void Relocate_Click(object sender, RoutedEventArgs e) => await ChooseAsync(Item(sender));

    private async Task ChooseAsync(GameInstance? relocate)
    {
        if (!CanChange()) return;
        var directory = await FilePicker.FolderAsync();
        if (directory == null || !IsLoaded || !CanChange()) return;
        try
        {
            var item = Catalog.Register(directory, relocate);
            AppServices.SaveInstance(item == Catalog.Active);
            Refresh();
        }
        catch (InvalidOperationException ex) { Hint.Text = ex.Message; }
    }

    private bool Select(GameInstance item)
    {
        if (!CanChange()) return false;
        if (!InstanceCatalog.Valid(item.Path)) { Hint.Text = "请先重新定位游戏目录。"; return false; }
        if (item == Catalog.Active) return true;
        Catalog.Activate(item);
        AppServices.SaveInstance(true);
        Refresh();
        return true;
    }

    private void Select_Click(object sender, RoutedEventArgs e) => Select(Item(sender));
    private void Home_Click(object sender, RoutedEventArgs e)
    {
        if (Select(Item(sender))) App.Shell.Navigate(nameof(LaunchPage));
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        try { PathToExplorer.Open(Item(sender).Path); }
        catch (Exception ex) { Hint.Text = $"无法打开目录：{ex.Message}"; }
    }

    private async void Rename_Click(object sender, RoutedEventArgs e)
    {
        var item = Item(sender);
        var dialog = new TextInputDialog("重命名实例", "实例名称", item.Name);
        if (!await dialog.ShowAsync(this) || !IsLoaded || !Catalog.Items.Contains(item)) return;
        var name = dialog.InputText.Trim();
        if (name.Length is 0 or > 64) { Hint.Text = "请输入 1 至 64 个字符的名称。"; return; }
        item.Name = name;
        AppServices.SaveInstance(false);
        Refresh();
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        var item = Item(sender);
        if (!CanChange()) return;
        var note = Catalog.Items.Count == 1 ? "这是最后一个实例。移除后需要重新添加目录才能启动。" : "";
        if (!await ConfirmDialog.ConfirmAsync(this, "移除实例记录", $"将从列表移除「{item.Name}」。游戏、Mod 和配置文件都会保留。{note}\n\n{item.Path}", "移除记录")) return;
        if (!IsLoaded || !CanChange() || !Catalog.Items.Contains(item)) return;
        var active = Catalog.Active == item;
        Catalog.Remove(item);
        AppServices.SaveInstance(active);
        Refresh();
    }
}
