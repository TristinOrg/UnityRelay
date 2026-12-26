namespace UnityRelay.Unity;

/// <summary>Separates reconnecting installed editors from permission to add a dependency.</summary>
public sealed class ConnectionPreferences
{
    private readonly string _directory;
    private string ConnectFlag => Path.Combine(_directory, "auto-connect");
    private string InstallFlag => Path.Combine(_directory, "auto-install");

    public bool AutoConnect { get; private set; }
    public bool AutoInstall { get; private set; }

    public ConnectionPreferences(string? directory = null)
    {
        _directory = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UnityRelay");
        // Legacy builds disabled reconnect by removing the flag but keeping its directory.
        AutoConnect = !Directory.Exists(_directory) || File.Exists(ConnectFlag);
        AutoInstall = File.Exists(InstallFlag);
    }

    public void Set(bool install, bool enabled)
    {
        Directory.CreateDirectory(_directory);
        if (install && AutoConnect && !File.Exists(ConnectFlag))
            File.WriteAllText(ConnectFlag, "");
        var file = install ? InstallFlag : ConnectFlag;
        if (enabled) File.WriteAllText(file, "");
        else File.Delete(file);
        if (install) AutoInstall = enabled;
        else AutoConnect = enabled;
    }

    public bool ShouldConnect(PackageStatus package) =>
        AutoConnect && (package.State == "current" || AutoInstall && package.State == "absent");
}
