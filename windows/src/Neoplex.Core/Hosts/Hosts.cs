using System.Collections.Concurrent;

namespace Neoplex.Core.Nvim;

/// <summary>The hosts Neoplex can run nvim on: Windows, and each installed WSL distro.</summary>
public static class Hosts
{
    public static WindowsHost Windows { get; } = new();

    private static readonly ConcurrentDictionary<string, WslHost> Distros = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when wsl.exe is installed.</summary>
    public static bool WslInstalled => WslExe.Executable is not null;

    /// <summary>The host for <paramref name="distro"/>, one per distro for the life of the process.</summary>
    public static WslHost Wsl(string distro) => Distros.GetOrAdd(distro, d => new WslHost(d));

    public static INvimHost Get(HostId id) => id is HostId.InWsl w ? Wsl(w.Distro) : Windows;

    /// <summary>The host an address lives on. SSH addresses have none yet; they count as Windows, which refuses them.</summary>
    public static INvimHost For(NvimAddress address) =>
        address is NvimAddress.Wsl w && w.Distro.Length > 0 ? Wsl(w.Distro) : Windows;

    public static INvimHost For(string address) => For(NvimAddress.Parse(address));

    /// <summary>
    /// The installed distros that can be hosts, the default first. Helper
    /// distros of Docker and Rancher Desktop are left out: they have no nvim
    /// and no user shell.
    /// </summary>
    public static async Task<List<WslHost>> DistrosAsync(bool running = false, CancellationToken cancel = default)
    {
        List<string> names;
        try { names = await WslExe.ListDistrosAsync(running, cancel); }
        catch (HostException) { return []; }
        return [.. names.Where(n => !IsHelperDistro(n)).Select(Wsl)];
    }

    /// <summary>Windows, then every installed distro.</summary>
    public static async Task<List<INvimHost>> AllAsync(CancellationToken cancel = default) =>
        [Windows, .. await DistrosAsync(cancel: cancel)];

    internal static bool IsHelperDistro(string name) =>
        name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("rancher-desktop", StringComparison.OrdinalIgnoreCase);
}
