using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RepoTracker.Infrastructure.Updates;

public enum UpdateIssue { Source, NotPublished, Signature, InvalidPackage, FullSetup, LocalChanges, Busy, Launch, Rollback }

public sealed class UpdateException(UpdateIssue issue, Exception? inner = null) : IOException(issue.ToString(), inner)
{
    public UpdateIssue Issue { get; } = issue;
}

internal sealed record PackageFile(string Path, long Bytes, string Sha256);

internal sealed record UpdatePackage(int FormatVersion, string Product, string RuntimeIdentifier, string Version, PackageFile[] Files)
{
    internal const string App = "RepoTracker.Desktop.exe";
    internal const string Index = "package-manifest.json";
    internal const string Inventory = "installed-files.sha256";
    internal const int MaxIndex = 2 * 1024 * 1024;
    internal const int MaxFile = 128 * 1024 * 1024;
    internal static readonly JsonSerializerOptions Json = new() { AllowDuplicateProperties = false, MaxDepth = 16 };
    private static readonly Regex BadPart = new(@"^(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static UpdatePackage Parse(byte[] bytes)
    {
        try
        {
            var value = JsonSerializer.Deserialize<UpdatePackage>(bytes, Json);
            if (value is not { FormatVersion: 1, Product: "RepoTracker", RuntimeIdentifier: "win-x64", Files.Length: > 0 and <= 2048 } ||
                !System.Version.TryParse(value.Version, out var version) || version.Build < 0 || version.Revision >= 0 ||
                version.ToString() != value.Version || version.Major > 65535 || version.Minor > 65535 || version.Build > 65535)
                throw new UpdateException(UpdateIssue.InvalidPackage);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Index, Inventory, "installed.ini", UpdateAgent.HostName };
            foreach (var file in value.Files)
            {
                if (file is not { Path.Length: > 0 and <= 200, Sha256.Length: 64, Bytes: >= 0 and <= MaxFile } ||
                    !file.Sha256.All(char.IsAsciiHexDigitUpper) || !paths.Add(file.Path) ||
                    file.Path.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
                    file.Path.Split('/').Any(part => part.Length == 0 || part[0] is '.' or ' ' || part[^1] is '.' or ' ' ||
                        BadPart.IsMatch(part) || part.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '+' or ' '))))
                    throw new UpdateException(UpdateIssue.InvalidPackage);
            }
            if (!paths.Contains(App) || value.Files.Sum(file => file.Bytes) > 768L * 1024 * 1024)
                throw new UpdateException(UpdateIssue.InvalidPackage);
            return value;
        }
        catch (JsonException error) { throw new UpdateException(UpdateIssue.InvalidPackage, error); }
    }

    public static byte[] ReadIndex(string root)
    {
        var file = LocalFile(root, Index);
        using var input = File.OpenRead(file);
        if (input.Length > MaxIndex) throw new UpdateException(UpdateIssue.InvalidPackage);
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    // No UNC paths, aliases or directory links in either installation or staging trees.
    internal static string DirectoryPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith('\\') || path.StartsWith('/') || path[1] != ':' ||
            path.AsSpan(2).Contains(':')) throw new UpdateException(UpdateIssue.Source);
        var directory = new DirectoryInfo(path);
        if (directory.Parent is null || !directory.Exists || new DriveInfo(directory.Root.FullName).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new UpdateException(UpdateIssue.Source);
        for (var part = directory; part != null; part = part.Parent)
            if ((part.Attributes & FileAttributes.ReparsePoint) != 0) throw new UpdateException(UpdateIssue.Source);
        return Path.TrimEndingDirectorySeparator(directory.FullName);
    }

    public static string LocalFile(string root, string relative)
    {
        var path = Path.GetFullPath(relative, root);
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new UpdateException(UpdateIssue.InvalidPackage);
        for (var entry = path; !string.Equals(entry, root, StringComparison.OrdinalIgnoreCase); entry = Path.GetDirectoryName(entry)!)
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) throw new UpdateException(UpdateIssue.LocalChanges);
        return path;
    }

    public static void VerifyFile(string path, PackageFile file, UpdateIssue issue)
    {
        using var input = File.OpenRead(path);
        if (input.Length != file.Bytes || Convert.ToHexString(SHA256.HashData(input)) != file.Sha256)
            throw new UpdateException(issue);
    }

    public void Verify(string root, CancellationToken cancellationToken = default)
    {
        foreach (var file in Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            VerifyFile(LocalFile(root, file.Path), file, UpdateIssue.LocalChanges);
        }
    }
}

// Only a signed release may supply file names, sizes and executable content.
internal sealed record SignedRelease(UpdatePackage Package, byte[] Manifest, long[] DownloadBytes, bool Bundled)
{
    private sealed record Envelope(byte[] Payload, byte[] Signature);
    private sealed record Payload(int Format, byte[] Package, long[] DownloadBytes, bool Bundled = false);
    internal static readonly byte[] PublicKey = ReadKey();

    private static byte[] ReadKey()
    {
        using var stream = typeof(SignedRelease).Assembly.GetManifestResourceStream("RepoTracker.ReleaseKey")!;
        using var reader = new StreamReader(stream);
        return Convert.FromBase64String(reader.ReadToEnd().Trim());
    }

    public static SignedRelease Read(byte[] content, byte[] publicKey)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(content, UpdatePackage.Json);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out var read);
            if (read != publicKey.Length || envelope is not { Payload.Length: > 0, Signature.Length: 64 } ||
                !key.VerifyData(envelope.Payload, envelope.Signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw new UpdateException(UpdateIssue.Signature);
            var payload = JsonSerializer.Deserialize<Payload>(envelope.Payload, UpdatePackage.Json);
            if (payload is not { Format: 1, Package.Length: > 0 and <= UpdatePackage.MaxIndex, DownloadBytes: not null })
                throw new UpdateException(UpdateIssue.InvalidPackage);
            var package = UpdatePackage.Parse(payload.Package);
            if (payload.DownloadBytes.Length != package.Files.Length ||
                payload.DownloadBytes.Where((size, i) => size <= 0 || size > package.Files[i].Bytes + 65536).Any())
                throw new UpdateException(UpdateIssue.InvalidPackage);
            return new(package, payload.Package, payload.DownloadBytes, payload.Bundled);
        }
        catch (Exception error) when (error is CryptographicException or JsonException or FormatException)
        { throw new UpdateException(UpdateIssue.Signature, error); }
    }
}
