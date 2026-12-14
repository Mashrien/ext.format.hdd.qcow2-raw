using System.Text;

namespace MnxDisk.Fat;

internal sealed partial class FatVolume {
    /// <summary>Formats only the selected volume region; the caller stages/commits the containing disk.</summary>
    internal static void Format(Stream disk, long offset, long length, Action check, string label = "MNX DISK", int preferredFatBits = 0) {
        Require(disk.CanRead && disk.CanWrite && disk.CanSeek && offset >= 0 && length >= 160 * 1024 && length % 512 == 0 &&
            offset <= disk.Length - length && length / 512 <= uint.MaxValue, "Invalid FAT formatting range.");
        int bits = preferredFatBits == 0 ? length <= 4 * 1024 * 1024 ? 12 : length <= 512L * 1024 * 1024 ? 16 : 32 : preferredFatBits;
        Require(bits is 12 or 16 or 32, "FAT format must be FAT12, FAT16, or FAT32.");
        int reserved = bits == 32 ? 32 : 1;
        int rootEntries = bits == 32 ? 0 : bits == 12 ? 224 : 512;
        int rootSectors = (rootEntries * 32 + 511) / 512;
        long totalSectors = length / 512;
        int clusterSectors = 0;
        int fatSectors = 0;
        int clusters = 0;
        for (int sectors = 1; sectors <= 128; sectors *= 2) {
            long tableSectors = 1;
            for (int attempt = 0; attempt < 32; attempt++) {
                long availableClusters = (totalSectors - reserved - rootSectors - 2 * tableSectors) / sectors;
                if (availableClusters <= 0) { break; }
                long required = ((availableClusters + 2) * bits + 4095) / 4096;
                if (required <= tableSectors) { break; }
                tableSectors = required;
                }
            long count = (totalSectors - reserved - rootSectors - 2 * tableSectors) / sectors;
            bool valid = bits == 12 ? count is >= 1 and < 4085 : bits == 16 ? count is >= 4085 and < 65525 : count is >= 65525 and <= MaximumClusters;
            if (valid && tableSectors * 512 <= 32 * 1024 * 1024) {
                clusterSectors = sectors; fatSectors = (int)tableSectors; clusters = (int)count; break;
                }
            }
        Require(clusterSectors > 0, "Capacity cannot be represented by the selected bounded FAT profile.");
        byte[] boot = new byte[512];
        boot[0] = 0xeb; boot[1] = bits == 32 ? (byte)0x58 : (byte)0x3c; boot[2] = 0x90;
        Encoding.ASCII.GetBytes("MNXDISK ").CopyTo(boot, 3);
        Put16(boot, 11, 512); boot[13] = (byte)clusterSectors; Put16(boot, 14, (ushort)reserved); boot[16] = 2;
        Put16(boot, 17, (ushort)rootEntries);
        if (totalSectors <= ushort.MaxValue) { Put16(boot, 19, (ushort)totalSectors); }
        else { Put32(boot, 32, (uint)totalSectors); }
        boot[21] = bits == 12 ? (byte)0xf0 : (byte)0xf8;
        Put16(boot, 24, 18); Put16(boot, 26, 2); Put32(boot, 28, checked((uint)(offset / 512)));
        int extended = bits == 32 ? 64 : 36;
        if (bits == 32) {
            Put32(boot, 36, (uint)fatSectors); Put32(boot, 44, 2); Put16(boot, 48, 1); Put16(boot, 50, 6);
            }
        else { Put16(boot, 22, (ushort)fatSectors); }
        boot[extended] = bits == 12 ? (byte)0 : (byte)0x80;
        boot[extended + 2] = 0x29;
        Put32(boot, extended + 3, (uint)Random.Shared.NextInt64(0, 1L << 32));
        string volumeLabel = new string(label.ToUpperInvariant().Select(character => char.IsAsciiLetterOrDigit(character) || character == ' ' ? character : '_').Take(11).ToArray()).PadRight(11);
        Encoding.ASCII.GetBytes(volumeLabel).CopyTo(boot, extended + 7);
        Encoding.ASCII.GetBytes(("FAT" + bits).PadRight(8)).CopyTo(boot, extended + 18);
        boot[510] = 0x55; boot[511] = 0xaa;
        byte[] zeros = new byte[128 * 1024];
        long initialized = (reserved + 2L * fatSectors + rootSectors + (bits == 32 ? clusterSectors : 0)) * 512;
        for (long position = 0; position < initialized; position += zeros.Length) {
            check(); disk.Position = offset + position; disk.Write(zeros.AsSpan(0, (int)Math.Min(zeros.Length, initialized - position)));
            }
        disk.Position = offset; disk.Write(boot);
        if (bits == 32) {
            disk.Position = offset + 6 * 512; disk.Write(boot);
            byte[] info = new byte[512];
            Put32(info, 0, 0x41615252); Put32(info, 484, 0x61417272); Put32(info, 488, (uint)clusters - 1); Put32(info, 492, 3); Put32(info, 508, 0xaa550000);
            disk.Position = offset + 512; disk.Write(info); disk.Position = offset + 7 * 512; disk.Write(info);
            }
        byte[] initial = bits == 12 ? new byte[] { boot[21], 0xff, 0xff } : bits == 16 ? new byte[] { boot[21], 0xff, 0xff, 0xff } :
            new byte[] { boot[21], 0xff, 0xff, 0x0f, 0xff, 0xff, 0xff, 0x0f, 0xff, 0xff, 0xff, 0x0f };
        for (int table = 0; table < 2; table++) { disk.Position = offset + (reserved + (long)table * fatSectors) * 512; disk.Write(initial); }
        // FAT12/16 place their fixed root after the FATs; FAT32's root cluster 2
        // begins at that same location because its fixed-root sector count is zero.
        // Keep the directory label consistent with the BPB volume-label field.
        byte[] labelRecord = new byte[32];
        Encoding.ASCII.GetBytes(volumeLabel).CopyTo(labelRecord, 0);
        labelRecord[11] = 0x08;
        check();
        disk.Position = offset + (reserved + 2L * fatSectors) * 512;
        disk.Write(labelRecord);
        disk.Flush();
        }
    }
