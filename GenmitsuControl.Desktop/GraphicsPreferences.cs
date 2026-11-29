using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GenmitsuControl.Desktop;

internal sealed record GraphicsDriverChoice(string Id, string Label)
{
    public override string ToString() => Label;
}

internal static class GraphicsPreferences
{
    internal const string DefaultDriver = "D3D9";
    internal static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MillBeam", "settings.json");

    internal static readonly GraphicsDriverChoice[] Choices =
    [
        new("Auto", "Auto-select"),
        new("D3D9", "DirectX 9"),
        new("D3D11", "DirectX 11"),
        new("OpenGL", "OpenGL Core Profile"),
        new("D3D12", "DirectX 12 (experimental)")
    ];

    internal static string DisplayName(string id) => id == "Software" ? "Software" :
        Choices.FirstOrDefault(choice => choice.Id == id)?.Label ?? id;

    internal static string Load(string path)
    {
        try
        {
            if (ReadDocument(path)["graphicsDriver"] is JsonValue value &&
                value.TryGetValue<string>(out var id) && Choices.Any(choice => choice.Id == id))
                return id;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return DefaultDriver;
    }

    internal static void Save(string path, string driver)
    {
        if (!Choices.Any(choice => choice.Id == driver)) throw new ArgumentOutOfRangeException(nameof(driver));
        var document = ReadDocument(path);
        document["graphicsDriver"] = driver;
        WriteDocument(path, document);
    }

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    /// <summary>Replaces the whole settings file through a temporary file, so an interrupted write never leaves partial JSON.</summary>
    internal static void WriteDocument(string path, JsonObject document)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temp, document.ToJsonString(IndentedJson));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>
    /// Reads the shared settings document. A missing or malformed file is an empty document;
    /// a file that exists but cannot be read throws, so callers never overwrite it blindly.
    /// </summary>
    internal static JsonObject ReadDocument(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var document = JsonNode.Parse(stream) as JsonObject ?? new JsonObject();
            // Materialize the property map here so duplicate keys follow the malformed-file path.
            _ = document.Count;
            return document;
        }
        catch (FileNotFoundException) { return new JsonObject(); }
        catch (DirectoryNotFoundException) { return new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
        catch (ArgumentException) { return new JsonObject(); }
    }
}
