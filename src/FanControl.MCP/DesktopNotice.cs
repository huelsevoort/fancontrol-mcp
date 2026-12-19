using System.Reflection;
using FanControl.Plugins;

namespace FanControl.MCP;

/// <summary>
/// Shows a short notice to the user in the FanControl desktop app: a Windows notification through the Microsoft Toolkit
/// notification library FanControl itself ships (looked up at run time, so a FanControl without it only loses the toast),
/// else FanControl's own message dialog (<see cref="IPluginDialog"/>, the plugin API). The Windows service has no desktop:
/// there it does nothing and the log, get_status and the MCP instructions carry the notice.
/// </summary>
internal static class DesktopNotice
{
    /// <returns>How it was shown ("toast", "dialog") or null.</returns>
    public static string? Show(string title, string text, string? url, IPluginDialog? dialog, bool desktop, Action<string> log)
    {
        if (!desktop) return null;
        try
        {
            if (TryToast(title, text, url)) return "toast";
        }
        catch (Exception e)
        {
            log($"Windows notification not available ({(e as TargetInvocationException)?.InnerException?.Message ?? e.Message}); using FanControl's dialog.");
        }
        if (dialog is null) return null;
        try
        {
            dialog.ShowMessageDialog($"{title}\n\n{text}{(url is null ? "" : "\n\n" + url)}")
                .ContinueWith(t => log($"FanControl dialog failed: {t.Exception?.GetBaseException().Message}"), TaskContinuationOptions.OnlyOnFaulted);
            return "dialog";
        }
        catch (Exception e)
        {
            log($"FanControl dialog failed: {e.Message}");
            return null;
        }
    }

    /// <summary>new ToastContentBuilder().AddText(title).AddText(text).SetProtocolActivation(url).Show(), by reflection.</summary>
    private static bool TryToast(string title, string text, string? url)
    {
        var builderType = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("Microsoft.Toolkit.Uwp.Notifications.ToastContentBuilder", false))
            .FirstOrDefault(t => t is not null)
            ?? Type.GetType("Microsoft.Toolkit.Uwp.Notifications.ToastContentBuilder, Microsoft.Toolkit.Uwp.Notifications", false);
        if (builderType is null) return false;
        var builder = Activator.CreateInstance(builderType)!;
        var addText = builderType.GetMethods().FirstOrDefault(m => m.Name == "AddText" && m.GetParameters() is { Length: > 0 } p && p[0].ParameterType == typeof(string));
        if (addText is null) return false;
        object?[] Args(string s) => addText.GetParameters().Select((p, i) => i == 0 ? s : Type.Missing).ToArray();
        builder = addText.Invoke(builder, BindingFlags.OptionalParamBinding, null, Args(title), null)!;
        builder = addText.Invoke(builder, BindingFlags.OptionalParamBinding, null, Args(text), null)!;
        if (url is not null && builderType.GetMethods().FirstOrDefault(m => m.Name == "SetProtocolActivation" && m.GetParameters().Length >= 1
                && m.GetParameters()[0].ParameterType == typeof(Uri)) is { } proto)
            builder = proto.Invoke(builder, BindingFlags.OptionalParamBinding, null, proto.GetParameters().Select((p, i) => i == 0 ? new Uri(url) : Type.Missing).ToArray(), null)!;
        var show = builderType.GetMethod("Show", Type.EmptyTypes);
        if (show is null) return false;
        show.Invoke(builder, null);
        return true;
    }
}
