using Microsoft.Win32;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace RepoTracker.Infrastructure.Updates;

internal interface IUpdateRegistration : IDisposable
{
    bool Installed { get; }
    void Commit(UpdatePackage current, UpdatePackage package);
    void Restore();
}

internal sealed class UpdateRegistration : IUpdateRegistration
{
    private const string Uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Septim.RepoTracker_is1";
    private readonly RegistryKey? key;
    private readonly Dictionary<string, object> original = [];
    public bool Installed => key is not null;

    private UpdateRegistration(RegistryKey? key)
    {
        this.key = key;
        if (key == null) return;
        foreach (var name in new[] { "DisplayVersion", "MajorVersion", "VersionMajor", "MinorVersion", "VersionMinor", "InstallDate", "EstimatedSize" })
            if (key.GetValue(name) is object current) original.Add(name, current);
    }

    public static UpdateRegistration Open(string root, string expected)
    {
        using var read = Registry.CurrentUser.OpenSubKey(Uninstall);
        var registered = read?.GetValue("Inno Setup: App Path") is string path &&
            string.Equals(Path.TrimEndingDirectorySeparator(path), root, StringComparison.OrdinalIgnoreCase);
        if (!registered && !File.Exists(Path.Combine(root, "installed.ini")) && !File.Exists(Path.Combine(root, UpdatePackage.Inventory)))
            return new(null);
        if (!registered || read!.GetValue("DisplayVersion") as string != expected ||
            !File.ReadLines(UpdatePackage.LocalFile(root, "installed.ini")).Contains("AppId=Septim.RepoTracker"))
            throw new UpdateException(UpdateIssue.FullSetup);
        CheckInventory(root);
        return new(Registry.CurrentUser.OpenSubKey(Uninstall, writable: true) ?? throw new UpdateException(UpdateIssue.FullSetup));
    }

    private static void CheckInventory(string root)
    {
        var manifest = UpdatePackage.ReadIndex(root);
        var files = UpdatePackage.Parse(manifest).Files.ToDictionary(f => f.Path.Replace('/', '\\'), f => f.Sha256, StringComparer.OrdinalIgnoreCase);
        files.Add(UpdatePackage.Index, Convert.ToHexString(SHA256.HashData(manifest)));
        foreach (var line in File.ReadLines(UpdatePackage.LocalFile(root, UpdatePackage.Inventory)))
            if (line.Length < 67 || line[64..66] != " *" || !files.Remove(line[66..], out var hash) || hash != line[..64])
                throw new UpdateException(UpdateIssue.LocalChanges);
        if (files.Count != 0) throw new UpdateException(UpdateIssue.LocalChanges);
    }

    internal static void WriteInventory(string file, SignedRelease release)
    {
        var files = release.Package.Files.ToDictionary(f => f.Path.Replace('/', '\\'), f => f.Sha256);
        files.Add(UpdatePackage.Index, Convert.ToHexString(SHA256.HashData(release.Manifest)));
        File.WriteAllLines(file, files.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
            .Select(f => $"{f.Value} *{f.Key}"), new UTF8Encoding(true));
    }

    public void Commit(UpdatePackage current, UpdatePackage package)
    {
        if (key == null) return;
        var version = Version.Parse(package.Version);
        var sizeDelta = checked((int)((package.Files.Sum(f => f.Bytes) - current.Files.Sum(f => f.Bytes)) / 1024));
        foreach (var name in original.Keys)
        {
            object next = name switch
            {
                "MajorVersion" or "VersionMajor" => version.Major,
                "MinorVersion" or "VersionMinor" => version.Minor,
                "InstallDate" => DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                "EstimatedSize" => checked((int)Math.Max(0, (int)original[name] + sizeDelta)),
                _ => package.Version
            };
            if (!Equals(original[name], next)) key.SetValue(name, next);
        }
        key.Flush();
        if (key.GetValue("DisplayVersion") as string != package.Version) throw new UpdateException(UpdateIssue.FullSetup);
    }

    public void Restore()
    {
        if (key == null) return;
        foreach (var (name, value) in original) key.SetValue(name, value);
        key.Flush();
    }

    public void Dispose() => key?.Dispose();
}
