using System.Text.Json;
using System.Text.Json.Serialization;

namespace Neoplex.Core.Nvim;

/// <summary>
/// Which host a server runs on: Windows, or a WSL distro (docs/design/hosts.md).
/// Written as <c>windows</c> or <c>wsl:Ubuntu</c> in settings and recent.json.
/// </summary>
[JsonConverter(typeof(HostIdJsonConverter))]
public abstract record HostId
{
    private HostId() { }

    /// <summary>nvim.exe on this machine.</summary>
    public sealed record OnWindows : HostId
    {
        public override string ToString() => "windows";
    }

    /// <summary>nvim in a WSL distro. Distro names compare without case, as wsl.exe does.</summary>
    public sealed record InWsl(string Distro) : HostId
    {
        public bool Equals(InWsl? other) => other is not null && string.Equals(Distro, other.Distro, StringComparison.OrdinalIgnoreCase);
        public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Distro);
        public override string ToString() => "wsl:" + Distro;
    }

    public static readonly HostId Windows = new OnWindows();

    public static HostId Wsl(string distro) => new InWsl(distro);

    public bool IsWindows => this is OnWindows;

    /// <summary>The distro, or null for Windows.</summary>
    public string? WslDistro => (this as InWsl)?.Distro;

    /// <summary>What menus call it: <c>Windows</c>, or the distro's name.</summary>
    public string Label => this is InWsl w ? w.Distro : "Windows";

    /// <summary>Reads <c>windows</c> or <c>wsl:&lt;distro&gt;</c>. Null for anything else.</summary>
    public static HostId? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (text.Equals("windows", StringComparison.OrdinalIgnoreCase)) return Windows;
        if (text.StartsWith("wsl:", StringComparison.OrdinalIgnoreCase) && text.Length > 4) return Wsl(text[4..]);
        return null;
    }
}

internal sealed class HostIdJsonConverter : JsonConverter<HostId>
{
    public override HostId? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String ? HostId.Parse(reader.GetString()) : null;

    public override void Write(Utf8JsonWriter writer, HostId value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
