using System.Security.Cryptography;
using System.Text;
using MnxDisk.Fat;

namespace DiskPlugin;

/// <summary>Edits the existing filesystem in a full staging copy, then atomically replaces the image.</summary>
internal static class ArchiveEditor {
    internal static PluginResponse Apply(PluginRequest request, string target, Action check) {
        string identity = OperatingSystem.IsWindows() ? target.ToUpperInvariant() : target;
        string mutexName = "mnx-fat-disk-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        using Mutex writer = new Mutex(false, mutexName);
        try { while (!writer.WaitOne(100)) { check(); } }
        catch (AbandonedMutexException) { }
        try { return Edit(request, target, check); }
        finally { writer.ReleaseMutex(); }
        }

    private static PluginResponse Edit(PluginRequest request, string target, Action check) {
        bool creating = request.Operation == "create";
        bool existed = ArchivePaths.Inspect(target).HasValue;
        if (creating) { ArchivePaths.CheckOutput(target, request.Overwrite); }
        else { ArchivePaths.CheckFile(target); }
        long originalLength = existed ? new FileInfo(target).Length : 0;
        DateTime originalTime = existed ? File.GetLastWriteTimeUtc(target) : default;
        using PendingFile stage = new PendingFile(target);
        if (creating) { DiskFormat.Create(stage.Output, target, check); }
        else {
            // Validate before making any changes. Copy physical container bytes so partitions,
            // container metadata, unused sectors and boot regions remain intact.
            using ArchiveSession original = new ArchiveSession(target, check);
            original.File.Position = 0;
            Streams.CopyExactly(original.File, stage.Output, original.File.Length, check);
            }
        using (Stream disk = DiskFormat.Open(stage.Output, true, check)) {
            IReadOnlyList<FatPartition> partitions = FatDisk.OpenVolumes(disk, check);
            if (request.Operation is "create" or "add") { AddSources(partitions, request, target, check); }
            else if (request.Operation == "replace") {
                if (request.Sources?.Length != 1) { throw new IOException("Replace requires exactly one source file."); }
                (FatVolume volume, string name) = Resolve(partitions, ArchivePaths.Entry(request.EntryPath));
                if (!volume.Entries.Any(entry => entry.Path.Equals(name, StringComparison.OrdinalIgnoreCase) && !entry.IsDirectory)) {
                    throw new FileNotFoundException("Replace requires an existing disk file.");
                    }
                AddFile(volume, name, ArchivePaths.AbsoluteFile(request.Sources[0]), target, true);
                }
            else if (request.Operation == "delete") {
                string[] names = request.EntryPaths ?? throw new IOException("Missing disk entries to delete.");
                List<string> selected = names.Select(ArchivePaths.Entry).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name.Length).ToList();
                List<string> removed = new List<string>();
                foreach (string path in selected) {
                    check();
                    if (removed.Any(parent => path.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase))) { continue; }
                    (FatVolume volume, string name) = Resolve(partitions, path);
                    volume.Remove(name);
                    removed.Add(path);
                    }
                }
            foreach (FatPartition partition in partitions) { partition.Volume.Flush(); }
            disk.Flush();
            }
        if (existed && !OperatingSystem.IsWindows()) { File.SetUnixFileMode(stage.Output.SafeFileHandle, File.GetUnixFileMode(target)); }
        stage.Finish();
        PluginResponse listing;
        using (ArchiveSession validated = new ArchiveSession(stage.Name, check)) { listing = validated.Listing(); }
        check();
        if (existed && (new FileInfo(target).Length != originalLength || File.GetLastWriteTimeUtc(target) != originalTime)) {
            throw new IOException("The disk image changed during the staged edit.");
            }
        stage.Commit(existed);
        return listing;
        }

    private static void AddSources(IReadOnlyList<FatPartition> partitions, PluginRequest request, string target, Action check) {
        string folder = string.IsNullOrEmpty(request.Folder) ? "" : ArchivePaths.Entry(request.Folder) + "/";
        Stack<(string Source, string Name)> pending = new Stack<(string, string)>();
        foreach (string source in request.Sources ?? Array.Empty<string>()) {
            string path = ArchivePaths.AbsoluteFile(source);
            pending.Push((path, folder + Path.GetFileName(path)));
            }
        int count = 0;
        while (pending.TryPop(out (string Source, string Name) item)) {
            check();
            if (++count > PluginProtocol.MaxEntries || ArchivePaths.DiskComparer.Equals(item.Source, target)) { throw new IOException("Too many sources or attempted disk self-inclusion."); }
            FileAttributes attributes = ArchivePaths.Inspect(item.Source) ?? throw new FileNotFoundException("Source does not exist.");
            (FatVolume volume, string name) = Resolve(partitions, ArchivePaths.Entry(item.Name));
            if (attributes.HasFlag(FileAttributes.Directory)) {
                volume.AddDirectory(name);
                foreach (string child in Directory.EnumerateFileSystemEntries(item.Source)) { pending.Push((child, item.Name + "/" + Path.GetFileName(child))); }
                }
            else { AddFile(volume, name, item.Source, target, false); }
            }
        }

    private static void AddFile(FatVolume volume, string name, string source, string target, bool overwrite) {
        if (ArchivePaths.DiskComparer.Equals(source, target)) { throw new IOException("Disk self-inclusion is not permitted."); }
        ArchivePaths.CheckFile(source);
        DateTime modified = File.GetLastWriteTimeUtc(source);
        using FileStream input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = input.Length;
        volume.AddFile(name, input, length, overwrite);
        if (input.Length != length || File.GetLastWriteTimeUtc(source) != modified) { throw new IOException("The source changed during the disk edit."); }
        }

    private static (FatVolume Volume, string Name) Resolve(IReadOnlyList<FatPartition> partitions, string path) {
        foreach (FatPartition partition in partitions) {
            if (partition.Name.Length == 0) { return (partition.Volume, path); }
            if (path.StartsWith(partition.Name + "/", StringComparison.OrdinalIgnoreCase)) { return (partition.Volume, path[(partition.Name.Length + 1)..]); }
            }
        if (partitions.Count == 1 && !path.Equals(partitions[0].Name, StringComparison.OrdinalIgnoreCase)) { return (partitions[0].Volume, path); }
        throw new IOException("Select a FAT partition directory before editing files; partition roots cannot be deleted or replaced.");
        }
    }
