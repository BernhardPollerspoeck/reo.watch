using System.Text.Json;
using ReoWatch.Nvr;

namespace ReoWatch.Settings;

/// <summary>Verbindungsdaten ohne Passwort in ~/.config/reo-watch/settings.json.</summary>
internal static class AppSettings
{
    private static string File => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "reo-watch", "settings.json");

    public static NvrConnection? Load()
    {
        try { return JsonSerializer.Deserialize<NvrConnection>(System.IO.File.ReadAllText(File)); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    public static void Save(NvrConnection c)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, JsonSerializer.Serialize(c, new JsonSerializerOptions { WriteIndented = true }));
    }
}
