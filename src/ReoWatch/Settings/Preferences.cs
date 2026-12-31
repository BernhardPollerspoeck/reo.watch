using System.Text.Json;

namespace ReoWatch.Settings;

/// <summary>Bedienvorlieben, unabhängig von der Verbindung.</summary>
public sealed record Preferences(string? ExportFolder = null, int PreRoll = 5, int PostRoll = 5, bool Muted = false)
{
    private static string File => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "reo-watch", "preferences.json");

    public static Preferences Load()
    {
        try { return JsonSerializer.Deserialize<Preferences>(System.IO.File.ReadAllText(File)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"[Fehler] {e.Message}"); }
    }
}
