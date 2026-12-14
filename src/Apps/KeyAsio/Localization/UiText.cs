using KeyAsio.Lang;

namespace KeyAsio.Application.Localization;

internal static class UiText
{
    public static string Get(string key, params object?[] args)
    {
        var text = SR.ResourceManager.GetString(key, SR.Culture) ?? key;
        return args.Length == 0 ? text : string.Format(text, args);
    }
}
