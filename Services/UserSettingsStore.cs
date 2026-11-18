using System.IO;
using System.Text.Json;
using NMUVpn.Models;

namespace NMUVpn.Services;

public sealed class UserSettingsStore
{
    private readonly string _settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "StartToday",
        "NMUVpn",
        "settings.json");

    public UserSettings Load()
    {
        if (!File.Exists(_settingsPath))
        {
            return new UserSettings();
        }

        var json = File.ReadAllText(_settingsPath);
        return JsonSerializer.Deserialize<UserSettings>(json)
            ?? throw new JsonException("The NMU VPN settings file did not contain valid settings.");
    }

    public void Save(UserSettings settings)
    {
        var directory = Path.GetDirectoryName(_settingsPath)
            ?? throw new InvalidOperationException("The settings directory could not be determined.");
        Directory.CreateDirectory(directory);

        var temporaryPath = _settingsPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings));
        File.Move(temporaryPath, _settingsPath, true);
    }
}
