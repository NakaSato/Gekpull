using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gekpull.Services;

/// <summary>
/// Settings that belong to the app rather than to a workspace (opening a workspace must not turn them off):
/// <c>settings.json</c> in the user's application-data folder (Gekpull). Only the running app reads and writes it;
/// tests never do.
/// </summary>
public sealed record AppSettings(string? WriteLogPath = null)
{
    public static string File =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Gekpull", "settings.json");

    /// <summary>The saved settings, or defaults when there are none or the file is unreadable.</summary>
    public static AppSettings Load()
    {
        try
        {
            return System.IO.File.Exists(File)
                ? JsonSerializer.Deserialize(System.IO.File.ReadAllText(File), AppSettingsJson.Default.AppSettings) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(File)!);
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this, AppSettingsJson.Default.AppSettings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // not worth bothering the user: the setting simply isn't remembered
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppSettings))]
internal partial class AppSettingsJson : JsonSerializerContext;
