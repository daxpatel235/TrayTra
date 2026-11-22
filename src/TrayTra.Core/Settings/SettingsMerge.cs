using System.Text.Json;
using System.Text.Json.Nodes;

namespace TrayTra.Core.Settings;

/// <summary>
/// Applies only what the user changed in an editor (the Settings window) on top of the live settings,
/// so changes made elsewhere while the editor was open (tray menu, Ctrl+Alt+F12, settings.json) are
/// kept instead of being overwritten by the editor's old copy.
/// </summary>
public static class SettingsMerge
{
    /// <param name="opened">The copy the editor started from.</param>
    /// <param name="edited">The editor's copy now.</param>
    /// <param name="current">The live settings now.</param>
    /// <returns>A new settings object: <paramref name="current"/> plus every value that differs between
    /// <paramref name="opened"/> and <paramref name="edited"/>.</returns>
    public static AppSettings ApplyChanges(AppSettings opened, AppSettings edited, AppSettings current)
    {
        var before = ToNode(opened);
        var after = ToNode(edited);
        var merged = ToNode(current);
        Copy(before, after, merged);
        var result = merged.Deserialize<AppSettings>(SettingsStore.JsonOptions)!;
        SettingsStore.Normalize(result);
        return result;
    }

    private static JsonObject ToNode(AppSettings s) =>
        JsonSerializer.SerializeToNode(s, SettingsStore.JsonOptions)!.AsObject();

    /// <summary>Copies every leaf of <paramref name="after"/> that differs from <paramref name="before"/> into <paramref name="target"/>.</summary>
    private static void Copy(JsonObject before, JsonObject after, JsonObject target)
    {
        foreach (var (key, newValue) in after)
        {
            var oldValue = before[key];
            if (newValue is JsonObject newObj && oldValue is JsonObject oldObj && target[key] is JsonObject targetObj)
                Copy(oldObj, newObj, targetObj); // sections: compare field by field
            else if (!JsonNode.DeepEquals(oldValue, newValue))
                target[key] = newValue?.DeepClone(); // a value (or a whole list) the user changed
        }
    }
}
