using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RepoTracker.Infrastructure.Updates;
using RepoTracker.Tests.Shared;

namespace RepoTracker.IntegrationTests;

public sealed class UpdateTests : IDisposable
{
    private readonly string root = new TestWorkspace().Root;
    private readonly string feed = new TestWorkspace().Root;
    private readonly ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly Dictionary<string, string> original = new()
    {
        [UpdatePackage.App] = "old", ["zh-Hans/test.dll"] = "old satellite", ["runtime.dll"] = "unchanged"
    };

    public UpdateTests()
    {
        Directory.CreateDirectory(Path.Combine(root, "zh-Hans"));
        foreach (var (name, contents) in original) File.WriteAllText(Path.Combine(root, name), contents);
        File.WriteAllText(Path.Combine(root, "personal.txt"), "preserve me");
        File.WriteAllBytes(Path.Combine(root, UpdatePackage.Index), Serialize("0.6.1", original));
    }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static byte[] Serialize(string version, Dictionary<string, string> contents) =>
        JsonSerializer.SerializeToUtf8Bytes(new UpdatePackage(1, "RepoTracker", "win-x64", version,
            contents.Select(kv => new PackageFile(kv.Key, Encoding.UTF8.GetByteCount(kv.Value), Digest(kv.Value))).ToArray()));

    private UpdateClient Publish(string version = "0.6.2", Action<Dictionary<string, string>>? edit = null, bool bundled = false)
    {
        var files = new Dictionary<string, string>(original) { [UpdatePackage.App] = "new", ["zh-Hans/test.dll"] = "新版本" };
        edit?.Invoke(files);
        var lengths = new List<long>();
        foreach (var contents in files.Values)
        {
            using var stream = new MemoryStream();
            using (var output = new BrotliStream(stream, CompressionLevel.Fastest, true)) output.Write(Encoding.UTF8.GetBytes(contents));
            lengths.Add(stream.Length);
            File.WriteAllBytes(Path.Combine(feed, Digest(contents) + ".br"), stream.ToArray());
        }
        var release = new { Format = 1, Package = Serialize(version, files), DownloadBytes = lengths };
        var payload = JsonSerializer.SerializeToUtf8Bytes(release);
        if (bundled)
        {
            File.WriteAllBytes(Path.Combine(feed, UpdateSource.Bundle),
                files.Values.SelectMany(value => File.ReadAllBytes(Path.Combine(feed, Digest(value) + ".br"))).ToArray());
            payload = JsonSerializer.SerializeToUtf8Bytes(new { release.Format, release.Package, release.DownloadBytes, Bundled = true });
        }
        var signed = JsonSerializer.SerializeToUtf8Bytes(new { Payload = payload, Signature = signer.SignData(payload, HashAlgorithmName.SHA256) });
        File.WriteAllBytes(Path.Combine(feed, UpdateSource.Feed), signed);
        return new(root, feed, signer.ExportSubjectPublicKeyInfo());
    }

    private void VerifyOriginal()
    {
        foreach (var (name, contents) in original) Assert.Equal(contents, File.ReadAllText(Path.Combine(root, name)));
        Assert.Equal(Serialize("0.6.1", original), UpdatePackage.ReadIndex(root));
        Assert.Equal("preserve me", File.ReadAllText(Path.Combine(root, "personal.txt")));
    }

    [Theory]
    [InlineData("0.6.1")]
    [InlineData("0.6.0")]
    public async Task NeverInstallsSameOrOlderRelease(string version)
    {
        var plan = await Publish(version).CheckAsync();
        Assert.False(plan.Available);
        Assert.Equal(0, plan.DownloadBytes);
        await Assert.ThrowsAsync<UpdateException>(() => plan.PrepareAsync());
        VerifyOriginal();
    }

    [Fact]
    public async Task UntrustedOrModifiedUpdateIndexCannotAuthorizeDownloads()
    {
        var client = Publish();
        var error = await Assert.ThrowsAsync<UpdateException>(() => new UpdateClient(root, feed).CheckAsync());
        Assert.Equal(UpdateIssue.Signature, error.Issue);
        var path = Path.Combine(feed, UpdateSource.Feed);
        var doc = JsonSerializer.Deserialize<Dictionary<string, byte[]>>(File.ReadAllBytes(path))!;
        doc["Payload"][0] ^= 1;
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(doc));
        Assert.Equal(UpdateIssue.Signature, (await Assert.ThrowsAsync<UpdateException>(() => client.CheckAsync())).Issue);
        VerifyOriginal();
    }

    [Theory]
    [InlineData("../other.dll")]
    [InlineData("x:ads")]
    [InlineData("zh-Hans/../test.dll")]
    [InlineData("E:/Projects/test.dll")]
    [InlineData(@"x\danger.dll")]
    [InlineData("runtime.DLL")]
    [InlineData("con.txt")]
    [InlineData("installed.ini")]
    [InlineData("unins000.exe")]
    [InlineData("folder./test.dll")]
    public async Task RejectsUnsafePathsEvenWhenSigned(string unsafePath)
    {
        var client = Publish(edit: files => files.Add(unsafePath, "escape"));
        var error = await Assert.ThrowsAsync<UpdateException>(() => client.CheckAsync());
        Assert.Equal(UpdateIssue.InvalidPackage, error.Issue);
        VerifyOriginal();
    }

    [Fact]
    public async Task StructuralChangesRequireSetup()
    {
        var client = Publish(edit: files => files.Remove("runtime.dll"));
        Assert.Equal(UpdateIssue.FullSetup, (await Assert.ThrowsAsync<UpdateException>(() => client.CheckAsync())).Issue);
        VerifyOriginal();
    }

    [Theory]
    [InlineData("http://invalid.example/feed/")]
    [InlineData("file:///E:/Projects/test/")]
    [InlineData("https://example.invalid/path?channel=beta")]
    [InlineData("https://example.invalid/updates/#fragment")]
    [InlineData("//invalid.example/path")]
    public void OnlyLocalDirectoriesOrSecureRemoteBases(string address) =>
        Assert.Equal(UpdateIssue.Source, Assert.Throws<UpdateException>(() => new UpdateClient(root, address)).Issue);

    [Fact]
    public async Task CorruptedDownloadIsDiscardedBeforeHandoff()
    {
        var plan = await Publish().CheckAsync();
        var path = Path.Combine(feed, Digest("新版本") + ".br");
        var data = File.ReadAllBytes(path);
        data[data.Length / 2] ^= 17;
        File.WriteAllBytes(path, data);
        await Assert.ThrowsAsync<UpdateException>(() => plan.PrepareAsync());
        Assert.Empty(Directory.GetDirectories(root, PreparedUpdate.Prefix + "*"));
        VerifyOriginal();
    }

    [Fact]
    public async Task AModifiedHelperOrUnexpectedDllCannotBeLaunched()
    {
        var plan = await Publish().CheckAsync();
        using var staging = await plan.PrepareAsync();
        var file = Path.Combine(staging.Candidate, "unlisted.dll");
        File.WriteAllText(file, "unknown");
        Assert.Throws<UpdateException>(() => staging.VerifyCandidate(plan.Release, CancellationToken.None));
        File.Delete(file);
        File.WriteAllText(staging.Host, "modified");
        Assert.Throws<UpdateException>(() => staging.VerifyCandidate(plan.Release, CancellationToken.None));
        VerifyOriginal();
    }

    [Fact]
    public async Task IncompleteRollbackPreservesBackupInsteadOfOverwritingAnotherWritersChanges()
    {
        var plan = await Publish().CheckAsync();
        using var staging = await plan.PrepareAsync();
        var live = Path.Combine(root, UpdatePackage.App);
        var error = Assert.Throws<UpdateException>(() => UpdateTransaction.Apply(staging, plan, new Registration(), () =>
        {
            File.WriteAllText(live, "external change");
            return false;
        }));
        Assert.Equal(UpdateIssue.Rollback, error.Issue);
        Assert.Equal("external change", File.ReadAllText(live));
        Assert.Equal("old", File.ReadAllText(Path.Combine(staging.Work, "backup", UpdatePackage.App)));
        Assert.Equal("old satellite", File.ReadAllText(Path.Combine(root, "zh-Hans/test.dll")));
    }

    [Fact]
    public async Task CancellationCleansUpAndLeavesProfileAndProgramIntact()
    {
        var plan = await Publish().CheckAsync();
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            plan.PrepareAsync(new Callback(p => { if (p.Completed == 1) cancel.Cancel(); }), cancel.Token));
        Assert.Empty(Directory.GetDirectories(root, PreparedUpdate.Prefix + "*"));
        VerifyOriginal();
    }

    [Fact]
    public async Task ConcurrentLocalModificationCannotBeOverwritten()
    {
        var plan = await Publish().CheckAsync();
        using var staging = await plan.PrepareAsync();
        var live = Path.Combine(root, UpdatePackage.App);
        File.WriteAllText(live, "edited by user");
        Assert.Equal(UpdateIssue.LocalChanges, Assert.Throws<UpdateException>(() =>
            UpdateTransaction.Apply(staging, plan, new Registration(), () => true)).Issue);
        Assert.Equal("edited by user", File.ReadAllText(live));
    }

    [Fact]
    public async Task ReadOnlySecondFileRestoresAlreadyReplacedFirstFile()
    {
        var plan = await Publish().CheckAsync();
        using var staging = await plan.PrepareAsync();
        using var lease = new FileStream(Path.Combine(root, "zh-Hans/test.dll"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var registration = new Registration();
        Assert.ThrowsAny<IOException>(() => UpdateTransaction.Apply(staging, plan, registration, () => true));
        Assert.False(registration.Committed);
        VerifyOriginal();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedStartupOrRegistryCommitRestoresFilesInventoryAndVersion(bool registryFailure)
    {
        var plan = await Publish().CheckAsync();
        using var staging = await plan.PrepareAsync();
        var inventory = Path.Combine(root, UpdatePackage.Inventory);
        File.WriteAllText(inventory, "old inventory");
        var registration = new Registration { Installed = true, Fail = registryFailure };
        Assert.ThrowsAny<IOException>(() => UpdateTransaction.Apply(staging, plan, registration, () =>
        {
            Assert.False(registryFailure);
            Assert.True(registration.Committed);
            Assert.Equal("new", File.ReadAllText(Path.Combine(root, UpdatePackage.App)));
            Assert.Contains(Digest("new"), File.ReadAllText(inventory));
            return false;
        }));
        Assert.True(registration.Restored);
        Assert.Equal("old inventory", File.ReadAllText(inventory));
        VerifyOriginal();
    }

    [Theory]
    [InlineData(false, "ok")]
    [InlineData(true, "ok")]
    [InlineData(true, "ignored")]
    [InlineData(true, "wrong-offset")]
    public async Task HttpUpdateDownloadsOnlyChangedFilesAndLeavesUnchangedFilesInPlace(bool bundled, string mode)
    {
        Publish(bundled: bundled);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var requests = new List<string>();
        var serve = Task.Run(async () =>
        {
            while (requests.Count < (mode == "ok" ? 3 : 2))
            {
                using var connection = await server.AcceptTcpClientAsync(timeout.Token);
                var stream = connection.GetStream();
                using var reader = new StreamReader(stream, leaveOpen: true);
                var request = (await reader.ReadLineAsync(timeout.Token))!.Split(' ')[1];
                string? range = null;
                while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } line)
                    if (line.StartsWith("Range: ", StringComparison.OrdinalIgnoreCase)) range = line[7..];
                var name = request.Split('/').Last();
                requests.Add(name);
                var content = File.ReadAllBytes(Path.Combine(feed, name));
                var status = "200 OK";
                if (name == UpdateSource.Bundle)
                {
                    var first = (int)new FileInfo(Path.Combine(feed, Digest("new") + ".br")).Length;
                    var second = (int)new FileInfo(Path.Combine(feed, Digest("新版本") + ".br")).Length;
                    var start = requests.Count == 2 ? 0 : first;
                    var end = requests.Count == 2 ? first - 1 : first + second - 1;
                    Assert.Equal($"bytes={start}-{end}", range);
                    if (mode != "ignored")
                    {
                        var reported = mode == "wrong-offset" ? start + 1 : start;
                        status = $"206 Partial Content\r\nContent-Range: bytes {reported}-{end}/{content.Length}";
                        content = content[start..(end + 1)];
                    }
                }
                else Assert.Null(range);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n"));
                await stream.WriteAsync(content);
            }
        });
        var client = new UpdateClient(root, $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/updates", signer.ExportSubjectPublicKeyInfo());
        var plan = await client.CheckAsync(timeout.Token);
        Assert.Equal(2, plan.Count);
        if (mode != "ok")
        {
            var error = await Assert.ThrowsAsync<UpdateException>(() => plan.PrepareAsync(null, timeout.Token));
            Assert.Equal(UpdateIssue.Source, error.Issue);
            await serve;
            VerifyOriginal();
            return;
        }
        var progress = new List<UpdateProgress>();
        using var session = await plan.PrepareAsync(new Callback(progress.Add), timeout.Token);
        await serve;
        if (bundled) Assert.Equal([UpdateSource.Feed, UpdateSource.Bundle, UpdateSource.Bundle], requests);
        else Assert.Equal([UpdateSource.Feed, Digest("new") + ".br", Digest("新版本") + ".br"], requests);
        Assert.Equal(plan.DownloadBytes, progress.Last().Received);
        VerifyOriginal();
        var runtime = Path.Combine(root, "runtime.dll");
        using var lease = new FileStream(runtime, FileMode.Open, FileAccess.Read, FileShare.Read);
        UpdateTransaction.Apply(session, plan, new Registration(), () => true);
        Assert.Equal("new", File.ReadAllText(Path.Combine(root, UpdatePackage.App)));
        Assert.Equal("新版本", File.ReadAllText(Path.Combine(root, "zh-Hans/test.dll")));
        Assert.Equal("preserve me", File.ReadAllText(Path.Combine(root, "personal.txt")));
        Assert.Equal("0.6.2", UpdatePackage.Parse(UpdatePackage.ReadIndex(root)).Version);
    }

    private sealed class Callback(Action<UpdateProgress> action) : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value) => action(value);
    }

    private sealed class Registration : IUpdateRegistration
    {
        public bool Installed { get; init; }
        public bool Fail { get; init; }
        public bool Committed { get; private set; }
        public bool Restored { get; private set; }
        public void Commit(UpdatePackage current, UpdatePackage package)
        {
            Committed = true;
            if (Fail) throw new IOException("Simulated failure");
        }
        public void Restore() => Restored = true;
        public void Dispose() { }
    }

    public void Dispose() => signer.Dispose();
}
