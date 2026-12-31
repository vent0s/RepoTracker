using System.Security.Cryptography;

namespace RepoTracker.Infrastructure.Updates;

internal static class UpdateTransaction
{
    // All replacements and backups stay on the destination volume. Never touch the external profile.
    public static void Apply(PreparedUpdate session, UpdatePlan plan, IUpdateRegistration registration, Func<bool> launch)
    {
        var root = plan.Root;
        plan.CheckBaseline(CancellationToken.None);
        var release = plan.Release;
        if (!UpdatePackage.ReadIndex(session.Candidate).AsSpan().SequenceEqual(release.Manifest))
            throw new UpdateException(UpdateIssue.InvalidPackage);
        release.Package.Verify(session.Candidate);
        var paths = plan.Changes.Select(i => release.Package.Files[i].Path).Append(UpdatePackage.Index).ToList();
        if (registration.Installed)
        {
            UpdateRegistration.WriteInventory(Path.Combine(session.Candidate, UpdatePackage.Inventory), release);
            paths.Add(UpdatePackage.Inventory);
        }

        var backup = Path.Combine(session.Work, "backup");
        Directory.CreateDirectory(backup);
        UpdatePackage.DirectoryPath(backup);
        var files = new List<(string Name, string Target, string Backup, string Before, string After)>();
        foreach (var path in paths)
        {
            var target = UpdatePackage.LocalFile(root, path);
            var copy = Path.Combine(backup, path);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(target, copy);
            var before = Hash(copy);
            var after = Hash(UpdatePackage.LocalFile(session.Candidate, path));
            if (before != Hash(target)) throw new UpdateException(UpdateIssue.LocalChanges);
            files.Add((path, target, copy, before, after));
        }
        // Verify the complete undo set before making a visible change.
        plan.CheckBaseline(CancellationToken.None);
        var replaced = 0;
        var registryStarted = false;
        var swap = Path.Combine(session.Work, "replace.tmp");
        try
        {
            foreach (var file in files)
            {
                File.Copy(UpdatePackage.LocalFile(session.Candidate, file.Name), swap);
                if (Hash(swap) != file.After || Hash(UpdatePackage.LocalFile(root, file.Name)) != file.Before)
                    throw new UpdateException(UpdateIssue.LocalChanges);
                File.Replace(swap, file.Target, null);
                replaced++;
            }
            release.Package.Verify(root);
            if (!UpdatePackage.ReadIndex(root).AsSpan().SequenceEqual(release.Manifest))
                throw new UpdateException(UpdateIssue.InvalidPackage);
            registryStarted = true;
            registration.Commit(plan.Current, release.Package);
            if (!launch()) throw new UpdateException(UpdateIssue.Launch);
        }
        catch (Exception failure)
        {
            // One blocked path must not prevent the other original files from being restored.
            var errors = new List<Exception>();
            for (int i = replaced - 1; i >= 0; i--)
            {
                var file = files[i];
                try
                {
                    var target = UpdatePackage.LocalFile(root, file.Name);
                    var undo = Path.Combine(session.Work, $"undo-{i}.tmp");
                    File.Copy(file.Backup, undo);
                    if (Hash(undo) != file.Before || Hash(target) != file.After)
                        throw new UpdateException(UpdateIssue.LocalChanges);
                    File.Replace(undo, target, null);
                    if (Hash(target) != file.Before) throw new IOException("Restored file failed verification.");
                }
                catch (Exception error) { errors.Add(error); }
            }
            if (registryStarted)
            {
                try { registration.Restore(); }
                catch (Exception error) { errors.Add(error); }
            }
            try { plan.CheckBaseline(CancellationToken.None); }
            catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0)
                throw new UpdateException(UpdateIssue.Rollback, new AggregateException([failure, .. errors]));
            throw;
        }
    }

    private static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
