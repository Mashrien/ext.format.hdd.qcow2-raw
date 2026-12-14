namespace DiskPlugin;

internal sealed class PendingFile : IDisposable {
    private readonly string _target;
    private bool _committed;
    internal string Name { get; }
    internal FileStream Output { get; }

    internal PendingFile(string target) {
        _target = target;
        Name = Path.Combine(Path.GetDirectoryName(target)!, ".disk-" + Guid.NewGuid().ToString("N") + ".tmp");
        FileStreamOptions options = new FileStreamOptions {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None
            };
        if (!OperatingSystem.IsWindows()) {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
        Output = new FileStream(Name, options);
        }

    internal void Finish() {
        Output.Flush(flushToDisk: true);
        Output.Dispose();
        }

    internal void Commit(bool overwrite) {
        ArchivePaths.CheckOutput(_target, overwrite);
        File.Move(Name, _target, overwrite);
        _committed = true;
        }

    public void Dispose() {
        Output.Dispose();
        if (!_committed) {
            File.Delete(Name);
            }
        }
    }
