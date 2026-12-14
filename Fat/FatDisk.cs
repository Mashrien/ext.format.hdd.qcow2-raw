using System.Buffers.Binary;

namespace MnxDisk.Fat;

internal sealed record FatPartition(string Name, long Offset, long Length, FatVolume Volume);

/// <summary>Finds FAT filesystems without mounting or extracting the disk image.</summary>
internal static class FatDisk {
    internal static IReadOnlyList<FatPartition> OpenVolumes(Stream disk, Action check) {
        if (!disk.CanSeek || disk.Length < 512) { throw new InvalidDataException("Disk image is too short."); }
        byte[] first = Read(disk, 0, 512);
        if (LooksLikeFat(first)) {
            return new FatPartition[] { new FatPartition("", 0, disk.Length, FatVolume.Open(disk, 0, disk.Length, check)) };
            }
        Require(first[510] == 0x55 && first[511] == 0xaa, "No FAT volume or partition table.");
        List<(int Number, long Offset, long Length)> regions = new List<(int, long, long)>();
        bool gpt = false;
        for (int index = 0; index < 4; index++) { gpt |= first[446 + index * 16 + 4] == 0xee; }
        if (gpt) { ReadGpt(disk, check, regions); }
        else { ReadMbr(disk, first, check, regions); }
        List<(long Start, long End)> ordered = regions.Select(region => (region.Offset, checked(region.Offset + region.Length))).OrderBy(region => region.Offset).ToList();
        for (int index = 1; index < ordered.Count; index++) { Require(ordered[index].Start >= ordered[index - 1].End, "Disk partitions overlap."); }
        List<FatPartition> volumes = new List<FatPartition>();
        foreach ((int number, long offset, long length) in regions) {
            check();
            byte[] boot = Read(disk, offset, 512);
            if (LooksLikeFat(boot)) {
                volumes.Add(new FatPartition("partition" + number, offset, length, FatVolume.Open(disk, offset, length, check)));
                }
            }
        Require(volumes.Count > 0, "This disk has no supported FAT12/16/32 filesystem. Other filesystems are not exposed as raw members.");
        return volumes;
        }

    private static bool LooksLikeFat(byte[] boot) {
        int sector = U16(boot, 11);
        return boot[510] == 0x55 && boot[511] == 0xaa && (boot[0] == 0xeb || boot[0] == 0xe9) && sector is 512 or 1024 or 2048 or 4096 &&
            boot[13] > 0 && (boot[13] & (boot[13] - 1)) == 0 && U16(boot, 14) > 0 && boot[16] is >= 1 and <= 4 &&
            (U16(boot, 22) > 0 || U32(boot, 36) > 0) && !boot.AsSpan(3, 8).SequenceEqual("NTFS    "u8) && !boot.AsSpan(3, 8).SequenceEqual("EXFAT   "u8);
        }

    private static void ReadMbr(Stream disk, byte[] first, Action check, List<(int Number, long Offset, long Length)> regions) {
        List<(long Base, long Length)> extended = new List<(long, long)>();
        for (int index = 0; index < 4; index++) {
            int position = 446 + index * 16;
            byte type = first[position + 4];
            uint start = U32(first, position + 8);
            uint sectors = U32(first, position + 12);
            Require(first[position] is 0 or 0x80, "Invalid MBR boot indicator.");
            if (type == 0) { Require(start == 0 && sectors == 0, "Invalid unused MBR partition."); continue; }
            long offset = start * 512L;
            long length = sectors * 512L;
            ValidateRange(disk, offset, length);
            if (type is 5 or 15 or 0x85) { extended.Add((offset, length)); }
            else { regions.Add((index + 1, offset, length)); }
            }
        int number = 5;
        foreach ((long baseOffset, long totalLength) in extended) {
            long next = baseOffset;
            HashSet<long> visited = new HashSet<long>();
            while (true) {
                check();
                Require(visited.Count < 128 && visited.Add(next) && next >= baseOffset && next <= baseOffset + totalLength - 512, "Cyclic or out-of-range extended partition.");
                byte[] ebr = Read(disk, next, 512);
                Require(ebr[510] == 0x55 && ebr[511] == 0xaa, "Invalid extended partition boot record.");
                byte type = ebr[450];
                long offset = checked(next + U32(ebr, 454) * 512L);
                long length = U32(ebr, 458) * 512L;
                Require(type != 0 && type is not 5 and not 15 and not 0x85, "Invalid logical partition type.");
                ValidateRange(disk, offset, length);
                Require(offset >= baseOffset && offset + length <= baseOffset + totalLength, "Logical partition exceeds its extended partition.");
                regions.Add((number++, offset, length));
                byte linkType = ebr[466];
                if (linkType == 0) { break; }
                Require(linkType is 5 or 15 or 0x85, "Invalid extended partition link.");
                next = checked(baseOffset + U32(ebr, 470) * 512L);
                }
            }
        }

    private static void ReadGpt(Stream disk, Action check, List<(int Number, long Offset, long Length)> regions) {
        byte[] header = Read(disk, 512, 512);
        Require(header.AsSpan(0, 8).SequenceEqual("EFI PART"u8), "Invalid GPT header.");
        uint headerSize = U32(header, 12);
        Require(U32(header, 8) == 0x00010000 && headerSize is >= 92 and <= 512 && U64(header, 24) == 1, "Unsupported GPT header.");
        uint headerCrc = U32(header, 16);
        header.AsSpan(16, 4).Clear();
        Require(Crc(header.AsSpan(0, (int)headerSize)) == headerCrc, "GPT header checksum mismatch.");
        ulong firstUsable = U64(header, 40);
        ulong lastUsable = U64(header, 48);
        ulong backup = U64(header, 32);
        Require(firstUsable <= lastUsable && lastUsable < (ulong)(disk.Length / 512) && backup < (ulong)(disk.Length / 512), "Invalid GPT usable range.");
        ulong entriesLba = U64(header, 72);
        uint count = U32(header, 80);
        uint size = U32(header, 84);
        Require(count is >= 1 and <= 4096 && size is >= 128 and <= 4096 && size % 128 == 0 && (long)count * size <= 16 * 1024 * 1024,
            "GPT partition table exceeds bounded limits.");
        byte[] entries = Read(disk, checked((long)entriesLba * 512), checked((int)(count * size)));
        Require(Crc(entries) == U32(header, 88), "GPT partition table checksum mismatch.");
        // Preserve foreign partitions and all GPT metadata; only FAT volume regions are edited.
        for (int index = 0; index < count; index++) {
            check();
            int entry = checked(index * (int)size);
            bool unused = true;
            for (int item = 0; item < 16; item++) { unused &= entries[entry + item] == 0; }
            if (unused) { continue; }
            ulong start = U64(entries, entry + 32);
            ulong end = U64(entries, entry + 40);
            Require(start >= firstUsable && start <= end && end <= lastUsable, "GPT partition exceeds usable sectors.");
            long offset = checked((long)start * 512);
            long length = checked((long)(end - start + 1) * 512);
            ValidateRange(disk, offset, length);
            regions.Add((index + 1, offset, length));
            }
        }

    private static void ValidateRange(Stream disk, long offset, long length) {
        Require(offset >= 512 && length >= 512 && offset <= disk.Length - length, "Disk partition exceeds container bounds.");
        }
    private static byte[] Read(Stream disk, long offset, int count) {
        Require(offset >= 0 && offset <= disk.Length - count, "Partition metadata exceeds the disk.");
        byte[] buffer = new byte[count];
        lock (disk) { disk.Position = offset; disk.ReadExactly(buffer); }
        return buffer;
        }
    private static ushort U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));
    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
    private static ulong U64(byte[] data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(offset, 8));
    private static uint Crc(ReadOnlySpan<byte> bytes) {
        uint result = uint.MaxValue;
        foreach (byte value in bytes) {
            result ^= value;
            for (int bit = 0; bit < 8; bit++) { result = (result & 1) != 0 ? (result >> 1) ^ 0xedb88320 : result >> 1; }
            }
        return ~result;
        }
    private static void Require(bool condition, string message) {
        if (!condition) { throw new InvalidDataException(message); }
        }
    }
