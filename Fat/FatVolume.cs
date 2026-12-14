using System.Buffers.Binary;
using System.Collections;
using System.Text;

namespace MnxDisk.Fat;

internal sealed record FatEntry(string Path, bool IsDirectory, long Length) {
    internal uint FirstCluster { get; init; }
    internal long RecordOffset { get; init; }
    internal long[] NameOffsets { get; init; } = Array.Empty<long>();
    internal byte[] ShortName { get; init; } = Array.Empty<byte>();
    }

/// <summary>Bounded FAT12/16/32 reader/editor over a caller-owned random-access disk stream.</summary>
internal sealed partial class FatVolume {
    private const int MaximumEntries = 250000;
    private const int MaximumClusters = 4 * 1024 * 1024;
    private const int MaximumDirectoryBytes = 16 * 1024 * 1024;
    private readonly Stream _disk;
    private readonly long _offset;
    private readonly long _length;
    private readonly Action _check;
    private readonly byte[] _fat;
    private readonly Dictionary<string, FatEntry> _entries = new Dictionary<string, FatEntry>(StringComparer.OrdinalIgnoreCase);
    private readonly int _sectorBytes;
    private readonly int _clusterBytes;
    private readonly int _reservedSectors;
    private readonly int _fatCount;
    private readonly int _fatSectors;
    private readonly int _rootEntries;
    private readonly int _clusterCount;
    private readonly int _bits;
    private readonly int _activeFat;
    private readonly bool _mirrored;
    private readonly long _dataOffset;
    private readonly long _rootOffset;
    private readonly uint _rootCluster;
    private readonly int _fsInfoSector;
    private readonly int _backupBootSector;
    private uint _allocationHint = 2;
    private bool _fatChanged;
    internal IReadOnlyList<FatEntry> Entries => _entries.Values.OrderBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    internal int FatBits => _bits;

    internal static FatVolume Open(Stream disk, long volumeOffset, long volumeLength, Action check) {
        return new FatVolume(disk, volumeOffset, volumeLength, check);
        }

    private FatVolume(Stream disk, long offset, long length, Action check) {
        Require(disk.CanRead && disk.CanSeek && offset >= 0 && length >= 512 && offset <= disk.Length - length, "Invalid FAT volume range.");
        _disk = disk;
        _offset = offset;
        _length = length;
        _check = check;
        byte[] boot = ReadAt(0, 512);
        Require(boot[510] == 0x55 && boot[511] == 0xaa && (boot[0] == 0xeb || boot[0] == 0xe9), "No FAT boot-sector signature.");
        _sectorBytes = U16(boot, 11);
        int sectorsPerCluster = boot[13];
        _reservedSectors = U16(boot, 14);
        _fatCount = boot[16];
        _rootEntries = U16(boot, 17);
        uint totalSectors = U16(boot, 19);
        if (totalSectors == 0) { totalSectors = U32(boot, 32); }
        _fatSectors = U16(boot, 22);
        if (_fatSectors == 0) { _fatSectors = checked((int)U32(boot, 36)); }
        Require(_sectorBytes is 512 or 1024 or 2048 or 4096 && sectorsPerCluster is >= 1 and <= 128 &&
            (sectorsPerCluster & (sectorsPerCluster - 1)) == 0 && _reservedSectors >= 1 && _fatCount is >= 1 and <= 4 && _fatSectors > 0,
            "Unsupported or invalid FAT geometry.");
        _clusterBytes = checked(_sectorBytes * sectorsPerCluster);
        long rootSectors = ((long)_rootEntries * 32 + _sectorBytes - 1) / _sectorBytes;
        long firstDataSector = _reservedSectors + (long)_fatCount * _fatSectors + rootSectors;
        Require(totalSectors > firstDataSector && (long)totalSectors * _sectorBytes <= length, "FAT geometry exceeds the volume.");
        _clusterCount = checked((int)((totalSectors - firstDataSector) / sectorsPerCluster));
        Require(_clusterCount is >= 1 and <= MaximumClusters, "FAT cluster count exceeds the bounded editor limit.");
        _bits = _clusterCount < 4085 ? 12 : _clusterCount < 65525 ? 16 : 32;
        Require((_bits == 32) == (_rootEntries == 0) && (_bits == 32) == (U16(boot, 22) == 0), "Inconsistent FAT type and BPB.");
        long fatBytes = (long)_fatSectors * _sectorBytes;
        Require(fatBytes <= 32 * 1024 * 1024 && fatBytes * 8 / _bits >= _clusterCount + 2L, "FAT table is too small or exceeds the memory limit.");
        _mirrored = _bits != 32 || (U16(boot, 40) & 0x80) == 0;
        _activeFat = _mirrored ? 0 : U16(boot, 40) & 15;
        Require(_activeFat < _fatCount && (_bits != 32 || U16(boot, 42) == 0), "Unsupported FAT version or active table.");
        _fat = ReadAt(((long)_reservedSectors + _activeFat * _fatSectors) * _sectorBytes, (int)fatBytes);
        if (_mirrored) {
            byte[] compare = new byte[Math.Min(128 * 1024, _fat.Length)];
            for (int table = 1; table < _fatCount; table++) {
                for (int position = 0; position < _fat.Length; position += compare.Length) {
                    _check();
                    int count = Math.Min(compare.Length, _fat.Length - position);
                    ReadAt(((long)_reservedSectors + table * _fatSectors) * _sectorBytes + position, compare.AsSpan(0, count));
                    Require(compare.AsSpan(0, count).SequenceEqual(_fat.AsSpan(position, count)), "FAT copies disagree; repair the disk before editing.");
                    }
                }
            }
        Require((_fat[0] == boot[21]) && IsEnd(GetFat(1)), "Invalid reserved FAT entries.");
        _dataOffset = firstDataSector * _sectorBytes;
        _rootOffset = ((long)_reservedSectors + _fatCount * _fatSectors) * _sectorBytes;
        _rootCluster = _bits == 32 ? U32(boot, 44) : 0;
        _fsInfoSector = _bits == 32 ? U16(boot, 48) : 0;
        _backupBootSector = _bits == 32 ? U16(boot, 50) : 0;
        if (_bits == 32) { Require(ValidCluster(_rootCluster), "Invalid FAT32 root cluster."); }
        Reload();
        }

    internal Stream OpenRead(string path) {
        FatEntry entry = Find(path);
        Require(!entry.IsDirectory, "The selected FAT entry is a directory.");
        return new FatFileStream(this, Chain(entry.FirstCluster), entry.Length);
        }

    private FatEntry Find(string path) {
        string normalized = Normalize(path);
        return _entries.TryGetValue(normalized, out FatEntry? entry) ? entry : throw new FileNotFoundException("FAT entry does not exist: " + normalized);
        }

    private void Reload() {
        _entries.Clear();
        BitArray allocated = new BitArray(_clusterCount + 2);
        Stack<(string Path, uint Cluster, int Depth)> pending = new Stack<(string, uint, int)>();
        pending.Push(("", _rootCluster, 0));
        while (pending.TryPop(out (string Path, uint Cluster, int Depth) directory)) {
            _check();
            Require(directory.Depth <= 128, "FAT directory nesting exceeds the host limit.");
            List<uint> directoryChain = Chain(directory.Cluster);
            Claim(directoryChain, allocated);
            List<long> slots = DirectorySlots(directory.Cluster, directoryChain);
            List<long> longOffsets = new List<long>();
            List<byte[]> longRecords = new List<byte[]>();
            foreach (long slot in slots) {
                _check();
                byte[] record = ReadAt(slot, 32);
                if (record[0] == 0) { break; }
                if (record[0] == 0xe5) { longOffsets.Clear(); longRecords.Clear(); continue; }
                if (record[11] == 0x0f) {
                    Require(longRecords.Count < 20, "Too many VFAT long-name records.");
                    longOffsets.Add(slot);
                    longRecords.Add(record);
                    continue;
                    }
                byte[] shortName = record.AsSpan(0, 11).ToArray();
                string name = longRecords.Count > 0 ? DecodeLongName(longRecords, shortName) : DecodeShortName(record);
                long[] nameOffsets = longOffsets.Append(slot).ToArray();
                longOffsets.Clear();
                longRecords.Clear();
                if ((record[11] & 8) != 0 || name is "." or "..") { continue; }
                Require((record[11] & 0xc0) == 0, "Unsupported FAT directory attributes.");
                string path = directory.Path.Length == 0 ? name : directory.Path + "/" + name;
                Require(Normalize(path) == path, "Invalid FAT filename.");
                uint firstCluster = U16(record, 26) | (_bits == 32 ? (uint)U16(record, 20) << 16 : 0);
                long size = U32(record, 28);
                bool isDirectory = (record[11] & 16) != 0;
                FatEntry entry = new FatEntry(path, isDirectory, isDirectory ? 0 : size) {
                    FirstCluster = firstCluster, RecordOffset = slot, NameOffsets = nameOffsets, ShortName = shortName
                    };
                Require(_entries.Count < MaximumEntries && _entries.TryAdd(path, entry), "Duplicate FAT path or excessive entry count.");
                if (isDirectory) {
                    Require(firstCluster != 0 && size == 0, "Invalid FAT directory cluster or size.");
                    pending.Push((path, firstCluster, directory.Depth + 1));
                    }
                else {
                    List<uint> clusters = Chain(firstCluster);
                    Require((long)clusters.Count * _clusterBytes >= size && (size != 0 || clusters.Count == 0), "FAT file allocation disagrees with its size.");
                    Claim(clusters, allocated);
                    }
                }
            }
        }

    private static void Claim(List<uint> clusters, BitArray allocated) {
        foreach (uint cluster in clusters) {
            Require(!allocated[(int)cluster], "FAT files or directories have cross-linked clusters.");
            allocated[(int)cluster] = true;
            }
        }

    private List<uint> Chain(uint first) {
        List<uint> result = new List<uint>();
        if (first == 0) { return result; }
        HashSet<uint> visited = new HashSet<uint>();
        uint current = first;
        while (true) {
            _check();
            Require(ValidCluster(current) && visited.Add(current) && result.Count < _clusterCount, "Invalid or cyclic FAT chain.");
            result.Add(current);
            uint next = GetFat(current);
            if (IsEnd(next)) { return result; }
            current = next;
            }
        }

    private List<long> DirectorySlots(uint cluster, List<uint>? knownChain = null) {
        List<long> slots = new List<long>();
        if (cluster == 0) {
            Require(_bits != 32, "FAT32 has no fixed root directory.");
            for (int record = 0; record < _rootEntries; record++) { slots.Add(_rootOffset + record * 32L); }
            }
        else {
            foreach (uint item in knownChain ?? Chain(cluster)) {
                Require(slots.Count * 32L + _clusterBytes <= MaximumDirectoryBytes, "FAT directory exceeds its bounded size.");
                long offset = ClusterOffset(item);
                for (int position = 0; position < _clusterBytes; position += 32) { slots.Add(offset + position); }
                }
            }
        return slots;
        }

    private uint GetFat(uint cluster) {
        if (_bits == 12) {
            int offset = checked((int)(cluster + cluster / 2));
            uint pair = U16(_fat, offset);
            return (cluster & 1) == 0 ? pair & 0xfff : pair >> 4;
            }
        return _bits == 16 ? U16(_fat, checked((int)cluster * 2)) : U32(_fat, checked((int)cluster * 4)) & 0x0fffffff;
        }

    private bool IsEnd(uint cluster) => cluster >= (_bits == 12 ? 0xff8U : _bits == 16 ? 0xfff8U : 0x0ffffff8U);
    private bool ValidCluster(uint cluster) => cluster >= 2 && cluster < _clusterCount + 2U;
    private long ClusterOffset(uint cluster) => _dataOffset + (cluster - 2L) * _clusterBytes;

    private byte[] ReadAt(long offset, int count) {
        byte[] bytes = new byte[count];
        ReadAt(offset, bytes);
        return bytes;
        }

    private void ReadAt(long offset, Span<byte> destination) {
        Require(offset >= 0 && offset <= _length - destination.Length, "FAT read exceeds volume bounds.");
        _check();
        lock (_disk) {
            _disk.Position = checked(_offset + offset);
            _disk.ReadExactly(destination);
            }
        }

    private void WriteAt(long offset, ReadOnlySpan<byte> source) {
        Require(_disk.CanWrite && offset >= 0 && offset <= _length - source.Length, "FAT write exceeds writable volume bounds.");
        _check();
        lock (_disk) {
            _disk.Position = checked(_offset + offset);
            _disk.Write(source);
            }
        }

    internal static string Normalize(string path) {
        string[] components = path.Replace('\\', '/').Split('/');
        Require(path.Length is > 0 and <= 4096 && components.Length <= 128, "FAT path exceeds host bounds.");
        foreach (string component in components) {
            Require(component.Length is > 0 and <= 255 && component is not "." and not ".." &&
                !component.EndsWith(' ') && !component.EndsWith('.') && !component.Any(character => character < 32 || "\"*/:<>?\\|".Contains(character)),
                "Invalid FAT filename component.");
            }
        return string.Join('/', components);
        }

    private static ushort U16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, 2));
    private static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));
    private static void Put16(Span<byte> bytes, int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.Slice(offset, 2), value);
    private static void Put32(Span<byte> bytes, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.Slice(offset, 4), value);
    private static void Require(bool condition, string message) {
        if (!condition) { throw new InvalidDataException(message); }
        }

    private sealed class FatFileStream : Stream {
        private readonly FatVolume _volume;
        private readonly List<uint> _clusters;
        private readonly long _length;
        private long _position;
        internal FatFileStream(FatVolume volume, List<uint> clusters, long length) {
            _volume = volume; _clusters = clusters; _length = length;
            }
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => true;
        public override long Length => _length;
        public override long Position { get => _position; set { ArgumentOutOfRangeException.ThrowIfNegative(value); _position = value; } }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer) {
            int read = 0;
            while (read < buffer.Length && _position < _length) {
                _volume._check();
                int index = checked((int)(_position / _volume._clusterBytes));
                int within = (int)(_position % _volume._clusterBytes);
                int count = (int)Math.Min(Math.Min(buffer.Length - read, _volume._clusterBytes - within), _length - _position);
                _volume.ReadAt(_volume.ClusterOffset(_clusters[index]) + within, buffer.Slice(read, count));
                _position += count;
                read += count;
                }
            return read;
            }
        public override long Seek(long offset, SeekOrigin origin) {
            Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => checked(_position + offset), SeekOrigin.End => checked(_length + offset), _ => throw new ArgumentOutOfRangeException(nameof(origin)) };
            return Position;
            }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
