using MnxDisk.Fat;

namespace DiskPlugin;

internal static class DiskFormat {
    internal static readonly PluginFormat Description = new PluginFormat(
        "hdd.qcow2-raw", "QCOW2 / RAW FAT filesystems", MnxPluginRelease.Version, "3.1.0", "3.1.999.65535",
        [".qcow2", ".qcow", ".img", ".raw"],
        [new PluginFormatVersion("2.0", "514649FB", NativeExports.AllActions),
         new PluginFormatVersion("1.0", "55AA", NativeExports.AllActions, MagicFlags.ExplicitRange, 510, 2)], "2.0");
    internal static Stream Open(Stream container, bool writable, Action check) {
        check();
        Span<byte> magic = stackalloc byte[4];
        container.Position = 0;
        container.ReadExactly(magic);
        container.Position = 0;
        return magic.SequenceEqual(new byte[] { 0x51, 0x46, 0x49, 0xfb }) ? new Qcow2Stream(container, writable, check) : new DiskStream(container);
        }
    internal static void Create(Stream container, string path, Action check) {
        const long capacity = 128L * 1024 * 1024;
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".qcow2" or ".qcow") {
            Qcow2Stream.Create(container, capacity, check);
            using Qcow2Stream disk = new Qcow2Stream(container, true, check);
            FatVolume.Format(disk, 0, disk.Length, check, "MNX DISK", 16);
            }
        else if (extension is ".raw" or ".img") {
            container.SetLength(capacity);
            FatVolume.Format(container, 0, container.Length, check, "MNX DISK", 16);
            }
        else { throw new NotSupportedException("Create requires .qcow2, .qcow, .img, or .raw."); }
        }
    }

/// <summary>Leaves the host-owned container open when a disk view is disposed.</summary>
internal sealed class DiskStream : Stream {
    private readonly Stream _file;
    internal DiskStream(Stream file) { _file = file; }
    public override bool CanRead => _file.CanRead;
    public override bool CanWrite => _file.CanWrite;
    public override bool CanSeek => true;
    public override long Length => _file.Length;
    public override long Position { get => _file.Position; set => _file.Position = value; }
    public override int Read(byte[] buffer, int offset, int count) => _file.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => _file.Read(buffer);
    public override void Write(byte[] buffer, int offset, int count) => _file.Write(buffer, offset, count);
    public override void Write(ReadOnlySpan<byte> buffer) => _file.Write(buffer);
    public override long Seek(long offset, SeekOrigin origin) => _file.Seek(offset, origin);
    public override void Flush() => _file.Flush();
    public override void SetLength(long value) => throw new NotSupportedException();
    }
