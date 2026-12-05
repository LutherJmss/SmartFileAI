using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SmartFileAI.Core.Interfaces;
using SmartFileAI.Core.Models.Entities;
using SmartFileAI.Core.Models.Enums;

namespace SmartFileAI.UI.ViewModels;

public sealed class QuarantineRowViewModel
{
    public QuarantineRowViewModel(QuarantineItem item) { Item = item; }

    public QuarantineItem Item { get; }
    public string Id => Item.Id;
    public string FileName => Item.FileName;
    public string SourcePath => Item.SourcePath;
    public string QuarantinePath => Item.QuarantinePath;
    public string SizeText => FormatSize(Item.Size);
    public string CreatedText => Item.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string StatusText => Item.Status switch
    {
        QuarantineStatus.PendingQuarantine => "隔离未完成",
        QuarantineStatus.Quarantined => "已隔离",
        QuarantineStatus.PendingRestore => "还原未完成",
        QuarantineStatus.Restored => "已还原",
        QuarantineStatus.Conflict => "冲突",
        QuarantineStatus.NeedsReview => "待核查",
        QuarantineStatus.Failed => "失败",
        _ => Item.Status.ToString()
    };
    public string Message => Item.Message ?? string.Empty;
    public bool CanRestore => Item.Status is QuarantineStatus.Quarantined
        or QuarantineStatus.Conflict or QuarantineStatus.NeedsReview or QuarantineStatus.PendingRestore;

    private static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes} B" : $"{value:0.##} {units[unit]}";
    }
}

public partial class QuarantineViewModel : ObservableObject
{
    private readonly IQuarantineService _service;

    [ObservableProperty] private ObservableCollection<QuarantineRowViewModel> _items = new();
    [ObservableProperty] private QuarantineRowViewModel? _selectedItem;
    [ObservableProperty] private string _statusMessage = "隔离区不释放磁盘空间；文件仍在本卷。";
    [ObservableProperty] private bool _isBusy;

    public QuarantineViewModel(IQuarantineService service) => _service = service;

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            await _service.ReconcileAsync();
            var items = await _service.GetItemsAsync(includeRestored: false);
            Items = new ObservableCollection<QuarantineRowViewModel>(
                System.Linq.Enumerable.Select(items, i => new QuarantineRowViewModel(i)));
            StatusMessage = $"隔离区：{Items.Count} 个条目；不释放磁盘空间。";
        }
        catch (Exception ex) { StatusMessage = $"隔离区加载失败：{ex.Message}"; }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task RestoreSelectedAsync()
    {
        if (SelectedItem is null) { StatusMessage = "请先选择一个隔离条目。"; return; }
        if (!SelectedItem.CanRestore) { StatusMessage = "该条目当前不可还原；请核查状态。"; return; }
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var outcome = await _service.RestoreAsync(SelectedItem.Id);
            string message = outcome.Status switch
            {
                QuarantineStatus.Restored => "还原完成；文件已回到原路径。",
                QuarantineStatus.Conflict => $"还原未执行：{outcome.Message}",
                QuarantineStatus.NeedsReview => $"还原结果待核查：{outcome.Message}",
                _ => $"还原未完成：{outcome.Message}"
            };
            await LoadAsync();
            StatusMessage = message;
        }
        catch (Exception ex) { StatusMessage = $"还原失败：{ex.Message}"; }
        finally { IsBusy = false; }
    }
}
