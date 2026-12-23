using System.Text.Json;

namespace ScanAligner.App;

internal static class Preferences
{
    private sealed record UserSettings(string Theme);
    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScanAligner", "settings.json");
    
    public static string Load()
    {
        if (!File.Exists(SettingsPath)) return "System";
        var settings = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(SettingsPath));
        return settings?.Theme is "Light" or "Dark" ? settings.Theme : "System";
    }

    public static void Save(string theme)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new UserSettings(theme)));
    }
}