using Microsoft.Windows.Storage.Pickers;

namespace AdofaiModManager.Services;

/// <summary>把系统选择器绑定到 Aurora 的顶层窗口，避免被模态向导遮挡。</summary>
internal static class FilePicker
{
    internal static async Task<string?> FolderAsync()
    {
        var picker = new FolderPicker(App.Shell.AppWindow.Id) { CommitButtonText = "选择游戏目录" };
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    internal static async Task<string?> OpenAsync(string action, params string[] extensions)
    {
        var picker = new FileOpenPicker(App.Shell.AppWindow.Id) { CommitButtonText = action };
        foreach (var extension in extensions) picker.FileTypeFilter.Add(extension);
        return (await picker.PickSingleFileAsync())?.Path;
    }
}
