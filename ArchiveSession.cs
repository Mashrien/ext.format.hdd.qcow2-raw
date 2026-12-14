using MnxDisk.Fat;

namespace DiskPlugin;

internal sealed class ArchiveSession : IDisposable {
    internal FileStream File { get; }
    internal Stream Disk { get; }
    internal IReadOnlyList<FatPartition> Volumes { get; }
    internal Dictionary<string, Member> Index { get; } = new Dictionary<string, Member>(StringComparer.OrdinalIgnoreCase);
    internal ArchiveSession(string path, Action check) {
        ArchivePaths.CheckFile(path);
        File = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try {
            Disk = DiskFormat.Open(File, false, check);
            Volumes = FatDisk.OpenVolumes(Disk, check);
            foreach (FatPartition partition in Volumes) {
                if (partition.Name.Length > 0) { Index.Add(partition.Name, new Member(partition.Name, 0, () => Stream.Null, true)); }
                foreach (FatEntry entry in partition.Volume.Entries) {
                    check();
                    string name = partition.Name.Length == 0 ? entry.Path : partition.Name + "/" + entry.Path;
                    ArchivePaths.Entry(name);
                    Member member = new Member(name, entry.Length, () => partition.Volume.OpenRead(entry.Path), entry.IsDirectory);
                    if (Index.Count >= PluginProtocol.MaxEntries || !Index.TryAdd(name, member)) {
                        throw new InvalidDataException("The FAT catalogue contains duplicate paths or exceeds the host limit.");
                        }
                    }
                }
            }
        catch { File.Dispose(); throw; }
        }
    internal Member Find(string? path) {
        string name = ArchivePaths.Entry(path);
        return Index.TryGetValue(name, out Member? member) ? member : throw new FileNotFoundException("Disk file does not exist: " + name);
        }
    internal PluginResponse Listing() {
        return new PluginResponse {
            ArchiveVersion = DiskFormat.Description.CurrentVersion, AvailableActions = NativeExports.AllActions,
            Entries = Index.Values.Select(member => new PluginEntry(member.Path, member.Length, member.IsDirectory)).ToArray()
            };
        }
    public void Dispose() { Disk.Dispose(); File.Dispose(); }
    }
