using KeyAsio.Application.Services;
using KeyAsio.Lang;
using Material.Icons;

namespace KeyAsio.Services;

public sealed record PresetModel(PresetMode Mode, string Title, string Description, MaterialIconKind Icon, string ColorOrKey)
{
    public static IReadOnlyList<PresetModel> All { get; } =
    [
        new(PresetMode.Fast, SRKeys.Preset_Fast, SRKeys.Preset_FastDescription, MaterialIconKind.Feather, "#D01373"),
        new(PresetMode.Extreme, SRKeys.Preset_Extreme, SRKeys.Preset_ExtremeDescription, MaterialIconKind.RocketLaunch, "SukiDangerColor")
    ];
}
