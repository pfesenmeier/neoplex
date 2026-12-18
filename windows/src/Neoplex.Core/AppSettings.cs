using System.Text.Json;
using System.Text.Json.Serialization;
using Neoplex.Core.Nvim;

namespace Neoplex.Core;

/// <summary>
/// The settings page's choices, kept in <c>%LOCALAPPDATA%\Neoplex\settings.json</c>.
/// A missing or broken file means the defaults. Settings say what a new
/// server runs, not which world Neoplex is in: changing them needs no restart
/// (docs/design/hosts.md, Settings).
/// </summary>
public sealed record AppSettings
{
    /// <summary>What a new server runs, unless the + dialog or the command line says otherwise.</summary>
    public ServerSpec DefaultServer { get; init; } = new(HostId.Windows, "");

    /// <summary>Before hosts: "Windows" or "Wsl". Read once to migrate, never written.</summary>
    [JsonPropertyName("host")]
    public string? LegacyHost { get; init; }

    /// <summary>Before hosts: the WSL mode's distro. Read once to migrate, never written.</summary>
    [JsonPropertyName("distro")]
    public string? LegacyDistro { get; init; }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Neoplex", "settings.json");

    public static AppSettings Load(string? path = null)
    {
        try
        {
            var settings = JsonSerializer.Deserialize(File.ReadAllText(path ?? DefaultPath), AppSettingsJson.Default.AppSettings) ?? new();
            return settings.Migrated();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    /// <summary>WSL mode with a distro becomes a default server in that distro, at home.</summary>
    private AppSettings Migrated()
    {
        if (LegacyHost is null && LegacyDistro is null) return this;
        var settings = this with { LegacyHost = null, LegacyDistro = null };
        if (string.Equals(LegacyHost, "Wsl", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(LegacyDistro)
            && DefaultServer.Host.IsWindows && DefaultServer.Folder.Length == 0)
            settings = settings with { DefaultServer = new ServerSpec(HostId.Wsl(LegacyDistro), "") };
        return settings;
    }

    /// <summary>Writes the file. False when it couldn't be written.</summary>
    public bool Save(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this with { LegacyHost = null, LegacyDistro = null }, AppSettingsJson.Default.AppSettings));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

[JsonSerializable(typeof(AppSettings))]
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal partial class AppSettingsJson : JsonSerializerContext;
