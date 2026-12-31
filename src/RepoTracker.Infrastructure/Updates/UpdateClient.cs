using System.Buffers;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;

namespace RepoTracker.Infrastructure.Updates;

public readonly record struct UpdateProgress(int Completed, int Total, long Received, long DownloadBytes);

internal sealed class UpdateSource
{
    internal const string Feed = "RepoTracker-win-x64.update.json";
    internal const string Bundle = "RepoTracker-win-x64.update.bin";
    internal const int MaxFeed = 4 * 1024 * 1024;
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        UseCookies = false, UseDefaultCredentials = false, AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None
    });
    private readonly string? directory;
    private readonly Uri? url;

    internal UpdateSource(string address)
    {
        if (string.IsNullOrWhiteSpace(address) || address.Length > 2048) throw new UpdateException(UpdateIssue.Source);
        if (Path.IsPathFullyQualified(address))
        {
            directory = UpdatePackage.DirectoryPath(address);
            return;
        }
        if (!Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out url) ||
            (url.Scheme != Uri.UriSchemeHttps && !(url.Scheme == Uri.UriSchemeHttp && url.Host is "127.0.0.1" or "[::1]")) ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
            throw new UpdateException(UpdateIssue.Source);
    }

    internal async Task<byte[]> ReadAsync(string name, int limit, CancellationToken cancellationToken,
        long? offset = null, long total = 0)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        try
        {
            if (directory != null)
            {
                var path = UpdatePackage.LocalFile(directory, name);
                await using var file = File.OpenRead(path);
                if (offset.HasValue ? file.Length != total : file.Length > limit)
                    throw new UpdateException(UpdateIssue.InvalidPackage);
                file.Position = offset ?? 0;
                var result = new byte[offset.HasValue ? limit : file.Length];
                await file.ReadExactlyAsync(result, ct).ConfigureAwait(false);
                return result;
            }
            var range = offset.HasValue ? new System.Net.Http.Headers.RangeHeaderValue(offset, offset + limit - 1) : null;
            using var response = await GetAsync(new Uri(url!, name), range, ct).ConfigureAwait(false);
            if (name == Feed && response.StatusCode == HttpStatusCode.NotFound)
                throw new UpdateException(UpdateIssue.NotPublished);
            response.EnsureSuccessStatusCode();
            // A mirror ignoring Range must not turn an incremental update into a full download.
            if (offset.HasValue && (response.StatusCode != HttpStatusCode.PartialContent ||
                response.Content.Headers.ContentRange is not { Unit: "bytes" } part ||
                part.From != offset || part.To != offset + limit - 1 || part.Length != total))
                throw new UpdateException(UpdateIssue.Source);
            if (response.Content.Headers.ContentLength > limit) throw new UpdateException(UpdateIssue.InvalidPackage);
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[limit + 1];
            var read = await input.ReadAtLeastAsync(buffer, buffer.Length, false, ct).ConfigureAwait(false);
            if (read > limit) throw new UpdateException(UpdateIssue.InvalidPackage);
            return buffer[..read];
        }
        catch (FileNotFoundException error) when (name == Feed) { throw new UpdateException(UpdateIssue.NotPublished, error); }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested) { throw new UpdateException(UpdateIssue.Source, error); }
    }

    private static async Task<HttpResponseMessage> GetAsync(Uri location, System.Net.Http.Headers.RangeHeaderValue? range,
        CancellationToken cancellationToken)
    {
        for (var hops = 0; hops <= 5; hops++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, location);
            request.Headers.UserAgent.ParseAdd("RepoTracker");
            request.Headers.Range = range;
            var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is not (HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or
                HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)) return response;
            using (response)
            {
                var value = response.Headers.Location;
                if (value == null || !Uri.TryCreate(location, value, out var target) || target.Scheme != Uri.UriSchemeHttps ||
                    target.UserInfo.Length != 0) throw new UpdateException(UpdateIssue.Source);
                location = target;
            }
        }
        throw new UpdateException(UpdateIssue.Source);
    }
}

public sealed class UpdateClient
{
    public const string ReleaseSource = "https://github.com/vent0s/RepoTracker/releases/latest/download";
    public static string LocalSource => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RepoTracker.Publisher", "stable");
    public static string DefaultSource => ReleaseSource;
    private readonly string root;
    private readonly UpdateSource source;
    private readonly byte[] key;

    public UpdateClient(string installation, string address) : this(installation, address, SignedRelease.PublicKey) { }
    internal UpdateClient(string installation, string address, byte[] key)
    {
        root = UpdatePackage.DirectoryPath(installation);
        source = new(address);
        this.key = key;
    }

    public async Task<UpdatePlan> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(Path.Combine(root, UpdatePackage.Index))) throw new UpdateException(UpdateIssue.FullSetup);
        var current = UpdatePackage.ReadIndex(root);
        var index = await source.ReadAsync(UpdateSource.Feed, UpdateSource.MaxFeed, cancellationToken).ConfigureAwait(false);
        return new(root, source, current, index, key);
    }
}

public sealed class UpdatePlan
{
    private readonly UpdateSource? source;
    private readonly byte[] currentIndex;
    private readonly byte[] signedIndex;
    internal readonly string Root;
    internal readonly UpdatePackage Current;
    internal readonly SignedRelease Release;
    internal readonly int[] Changes;

    public string CurrentVersion => Current.Version;
    public string NewVersion => Release.Package.Version;
    public bool Available => Version.Parse(NewVersion) > Version.Parse(CurrentVersion);
    public int Count => Changes.Length;
    public long DownloadBytes { get; }

    internal UpdatePlan(string root, UpdateSource? source, byte[] current, byte[] index, byte[] key)
    {
        Root = root;
        this.source = source;
        currentIndex = current;
        signedIndex = index;
        Current = UpdatePackage.Parse(current);
        Release = SignedRelease.Read(index, key);
        Changes = [];
        if (!Available) return;
        // Inno owns the set of installed paths. Structural changes require its full installer.
        var files = Current.Files.ToDictionary(item => item.Path, StringComparer.Ordinal);
        if (files.Count != Release.Package.Files.Length || Release.Package.Files.Any(item => !files.ContainsKey(item.Path)))
            throw new UpdateException(UpdateIssue.FullSetup);
        Changes = Enumerable.Range(0, files.Count).Where(i =>
        {
            var item = Release.Package.Files[i];
            return files[item.Path] != item;
        }).ToArray();
        DownloadBytes = Changes.Sum(i => Release.DownloadBytes[i]);
    }

    internal void CheckBaseline(CancellationToken cancellationToken)
    {
        if (!Available || !currentIndex.AsSpan().SequenceEqual(UpdatePackage.ReadIndex(Root)))
            throw new UpdateException(UpdateIssue.LocalChanges);
        Current.Verify(Root, cancellationToken);
    }

    public Task<PreparedUpdate> PrepareAsync(IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            CheckBaseline(cancellationToken);
            using var registration = UpdateRegistration.Open(Root, CurrentVersion);
            var session = new PreparedUpdate(Root, Guid.NewGuid());
            if (Directory.Exists(session.Work)) throw new UpdateException(UpdateIssue.Busy);
            Directory.CreateDirectory(session.Candidate);
            try
            {
                UpdatePackage.DirectoryPath(session.Candidate);
                var next = Release.Package;
                var changed = Changes.ToHashSet();
                int count = 0;
                long received = 0;
                long offset = 0;
                var total = Release.DownloadBytes.Sum();
                progress?.Report(new(0, Count, 0, DownloadBytes));
                for (var i = 0; i < next.Files.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var item = next.Files[i];
                    var start = offset;
                    offset += Release.DownloadBytes[i];
                    var dest = Path.Combine(session.Candidate, item.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    if (!changed.Contains(i))
                    {
                        // Shadow-copy the runtime locally. The helper cannot hold locks in the live application directory.
                        File.Copy(UpdatePackage.LocalFile(Root, item.Path), dest);
                        continue;
                    }
                    var expected = checked((int)Release.DownloadBytes[i]);
                    var compressed = Release.Bundled
                        ? await source!.ReadAsync(UpdateSource.Bundle, expected, cancellationToken, start, total).ConfigureAwait(false)
                        : await source!.ReadAsync(item.Sha256 + ".br", expected, cancellationToken).ConfigureAwait(false);
                    if (compressed.Length != expected) throw new UpdateException(UpdateIssue.InvalidPackage);
                    var bytes = Expand(compressed, item);
                    await File.WriteAllBytesAsync(dest, bytes, cancellationToken).ConfigureAwait(false);
                    received += compressed.Length;
                    progress?.Report(new(++count, Count, received, DownloadBytes));
                }
                await File.WriteAllBytesAsync(Path.Combine(session.Candidate, UpdatePackage.Index), Release.Manifest, cancellationToken).ConfigureAwait(false);
                await File.WriteAllBytesAsync(Path.Combine(session.Work, UpdateSource.Feed), signedIndex, cancellationToken).ConfigureAwait(false);
                await File.WriteAllBytesAsync(Path.Combine(session.Work, "before.json"), currentIndex, cancellationToken).ConfigureAwait(false);
                File.Copy(Path.Combine(session.Candidate, UpdatePackage.App), session.Host);
                session.VerifyCandidate(Release, cancellationToken);
                return session;
            }
            catch { session.Dispose(); throw; }
        }, cancellationToken);

    private static byte[] Expand(byte[] compressed, PackageFile item)
    {
        using var decoder = new BrotliDecoder();
        var bytes = new byte[checked((int)item.Bytes + 1)];
        if (decoder.Decompress(compressed, bytes, out var consumed, out var written) != OperationStatus.Done ||
            consumed != compressed.Length || written != item.Bytes ||
            Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, written))) != item.Sha256)
            throw new UpdateException(UpdateIssue.InvalidPackage);
        return bytes[..written];
    }
}
