using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Wyden.Core.Models;
using Wyden.UI.Rendering;

namespace Wyden.UI.ViewModels;

public sealed partial class InstanceCardViewModel : ViewModelBase
{
    private readonly bool _isEnglish;

    public InstanceCardViewModel(Instance model, string groupName, int defaultRamMb, bool isEnglish = false)
    {
        Model = model;
        GroupName = groupName;
        _isEnglish = isEnglish;
        _isPinned = model.IsPinned;
        EffectiveRamMb = model.Overrides.AllocatedRamMb ?? defaultRamMb;
        _iconBitmap = InstanceIconLibrary.ResolveIcon(model.IconPath, model.LoaderType);
        LoaderEmblem = IsometricVoxelIconEngine.GetLoaderEmblem(model.LoaderType);
    }

    public Instance Model { get; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public string MinecraftVersion => Model.MinecraftVersion;
    public ModLoaderType LoaderType => Model.LoaderType;
    public string? LoaderVersion => Model.LoaderVersion;
    public string GroupName { get; }
    public bool HasGroup => !string.IsNullOrWhiteSpace(Model.GroupId);
    public int EffectiveRamMb { get; }
    public IImage LoaderEmblem { get; }

    [ObservableProperty]
    private bool _isPinned;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private IImage _iconBitmap;

    public string LoaderBadge => LoaderType switch
    {
        ModLoaderType.Fabric => "Fabric",
        ModLoaderType.Quilt => "Quilt",
        ModLoaderType.Forge => "Forge",
        ModLoaderType.NeoForge => "NeoForge",
        _ => "Vanilla"
    };

    public string CompactMeta => $"{MinecraftVersion} · {LoaderBadge}";

    public string TileSubMeta
    {
        get
        {
            if (Model.LastPlayedAt is null)
                return LastPlayedShortLabel;
            if (Model.TotalPlaySeconds < 60)
                return LastPlayedShortLabel;
            return _isEnglish
                ? $"Played {PlaytimeLabel} · {LastPlayedShortLabel}"
                : $"В игре {PlaytimeLabel} · {LastPlayedShortLabel}";
        }
    }

    public string FullVersionSummary =>
        string.IsNullOrWhiteSpace(LoaderVersion)
            ? $"{MinecraftVersion} · {LoaderBadge}"
            : $"{MinecraftVersion} · {LoaderBadge} {LoaderVersion}";

    public string RamLabel => _isEnglish ? $"{EffectiveRamMb} MB" : $"{EffectiveRamMb} МБ";

    public string ShortRamLabel =>
        EffectiveRamMb % 1024 == 0
            ? (_isEnglish ? $"{EffectiveRamMb / 1024} GB" : $"{EffectiveRamMb / 1024} ГБ")
            : (_isEnglish ? $"{EffectiveRamMb / 1024.0:0.#} GB" : $"{EffectiveRamMb / 1024.0:0.#} ГБ");

    public string PlaytimeLabel
    {
        get
        {
            if (Model.TotalPlaySeconds < 60)
                return _isEnglish ? "< 1 min" : "< 1 мин";

            var ts = TimeSpan.FromSeconds(Model.TotalPlaySeconds);
            var hours = (int)ts.TotalHours;
            return _isEnglish
                ? (hours > 0 ? $"{hours}h {ts.Minutes:D2}m" : $"{ts.Minutes} min")
                : (hours > 0 ? $"{hours} ч {ts.Minutes:D2} м" : $"{ts.Minutes} мин");
        }
    }

    public string LastPlayedShortLabel
    {
        get
        {
            if (Model.LastPlayedAt is null)
                return _isEnglish ? "Never played" : "Не запускалась";

            var diff = DateTimeOffset.UtcNow - Model.LastPlayedAt.Value;
            if (diff.TotalMinutes < 2)
                return _isEnglish ? "Just now" : "Только что";
            if (diff.TotalMinutes < 60)
                return _isEnglish ? $"{(int)diff.TotalMinutes}m ago" : $"{(int)diff.TotalMinutes} мин назад";
            if (diff.TotalHours < 24)
                return _isEnglish ? $"{(int)diff.TotalHours}h ago" : $"{(int)diff.TotalHours} ч назад";
            if (diff.TotalDays < 2)
                return _isEnglish ? "Yesterday" : "Вчера";
            if (diff.TotalDays < 7)
                return _isEnglish ? $"{(int)diff.TotalDays}d ago" : $"{(int)diff.TotalDays} дн. назад";

            return Model.LastPlayedAt.Value.ToLocalTime().ToString("d MMM");
        }
    }

    public void RefreshIcon()
    {
        IconBitmap = InstanceIconLibrary.ResolveIcon(Model.IconPath, Model.LoaderType);
    }
}
