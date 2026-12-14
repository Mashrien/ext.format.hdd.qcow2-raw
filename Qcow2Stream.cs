using System.Buffers.Binary;

namespace DiskPlugin;

/// <summary>Bounded standard QCOW2 v2/v3 L1/L2 mapping and append-only sparse allocation.</summary>
internal sealed class Qcow2Stream : Stream {
    private const ulong Copied = 1UL << 63;
    private const ulong Compressed = 1UL << 62;
    private const ulong OffsetMask = 0x00fffffffffffe00UL;
    private readonly Stream _file;
    private readonly Action _check;
    private readonly bool _writable;
    private readonly int _version;
    private readonly int _clusterBytes;
    private readonly int _l2Entries;
    private readonly long _length;
    private readonly long _l1Offset;
    private readonly ulong[] _l1;
    private readonly long _refTableOffset;
    private readonly ulong[] _refTable;
    private readonly byte[] _l2Cache;
    private readonly byte[] _refCache;
    private long _l2CacheOffset = -1;
    private long _refCacheOffset = -1;
    private long _position;

    internal Qcow2Stream(Stream file, bool writable, Action check) {
        _file = file; _writable = writable; _check = check;
        Require(file.CanSeek && file.CanRead && (!writable || file.CanWrite) && file.Length >= 104, "Invalid QCOW2 backing stream.");
        byte[] header = ReadPhysical(0, 104);
        Require(header.AsSpan(0, 4).SequenceEqual(new byte[] { 0x51, 0x46, 0x49, 0xfb }), "Invalid QCOW2 signature.");
        _version = checked((int)U32(header, 4));
        Require(_version is 2 or 3 && U64(header, 8) == 0 && U32(header, 16) == 0 && U32(header, 32) == 0,
            "Only standalone, unencrypted QCOW2 versions 2 and 3 are supported; backing files are not followed.");
        int clusterBits = checked((int)U32(header, 20));
        Require(clusterBits is >= 9 and <= 21, "QCOW2 cluster size is outside the standard bounded range.");
        _clusterBytes = 1 << clusterBits;
        _l2Entries = _clusterBytes / 8;
        _length = checked((long)U64(header, 24));
        Require(_length > 0 && _length % 512 == 0 && _length <= 2L * 1024 * 1024 * 1024 * 1024, "QCOW2 virtual size exceeds the 2 TiB bounded profile.");
        Require(U32(header, 60) == 0 && U64(header, 64) == 0, "QCOW2 internal snapshots are unsupported; they are never discarded.");
        int headerLength = _version == 2 ? 72 : checked((int)U32(header, 100));
        if (_version == 3) {
            Require(U64(header, 72) == 0, "QCOW2 dirty/corrupt, external-data, alternate-compression, or extended-L2 features are unsupported.");
            Require(U64(header, 88) == 0, "QCOW2 auto-clear metadata is unsupported and will not be silently invalidated.");
            Require(U32(header, 96) == 4 && headerLength >= 104 && headerLength % 8 == 0, "QCOW2 requires standard 16-bit refcounts and a valid header length.");
            }
        Require(headerLength <= _clusterBytes, "QCOW2 header exceeds its first cluster.");
        ReadExtensions(headerLength);
        int l1Entries = checked((int)U32(header, 36));
        Require(l1Entries > 0 && l1Entries * 8L <= 32 * 1024 * 1024 && (long)l1Entries * _l2Entries * _clusterBytes >= _length,
            "QCOW2 L1 table does not cover its virtual size or exceeds its limit.");
        _l1Offset = checked((long)U64(header, 40));
        CheckClusterRange(_l1Offset, RoundClusters(l1Entries * 8L));
        _l1 = ReadTable(_l1Offset, l1Entries);
        int refClusters = checked((int)U32(header, 56));
        Require(refClusters > 0 && (long)refClusters * _clusterBytes <= 8 * 1024 * 1024, "QCOW2 refcount table exceeds its bounded limit.");
        _refTableOffset = checked((long)U64(header, 48));
        CheckClusterRange(_refTableOffset, (long)refClusters * _clusterBytes);
        _refTable = ReadTable(_refTableOffset, checked(refClusters * _clusterBytes / 8));
        _l2Cache = new byte[_clusterBytes];
        _refCache = new byte[_clusterBytes];
        ValidateMappings(refClusters);
        }

    private void ReadExtensions(int headerLength) {
        byte[] firstCluster = ReadPhysical(0, _clusterBytes);
        int offset = headerLength;
        HashSet<uint> types = new HashSet<uint>();
        while (offset + 8 <= firstCluster.Length) {
            uint type = U32(firstCluster, offset);
            uint length = U32(firstCluster, offset + 4);
            if (type == 0) { return; }
            Require(length <= firstCluster.Length - offset - 8 && types.Add(type), "Invalid QCOW2 header extensions.");
            Require(type is not 0x23852875 and not 0x0537be77 and not 0x44415441 and not 0xe2792aca,
                "QCOW2 bitmap, encryption, external-file, and backing-file extensions are unsupported.");
            offset = checked(offset + 8 + (int)((length + 7) & ~7U));
            }
        throw new InvalidDataException("QCOW2 header extensions have no terminator.");
        }

    private void ValidateMappings(int refClusters) {
        HashSet<long> claimed = new HashSet<long>();
        Claim(0, _clusterBytes, claimed);
        Claim(_l1Offset, RoundClusters(_l1.Length * 8L), claimed);
        Claim(_refTableOffset, (long)refClusters * _clusterBytes, claimed);
        foreach (ulong block in _refTable) {
            _check();
            if (block == 0) { continue; }
            Require((block & ~OffsetMask) == 0, "QCOW2 refcount block has reserved bits.");
            CheckClusterRange(checked((long)block), _clusterBytes);
            Claim((long)block, _clusterBytes, claimed);
            }
        foreach (ulong entry in _l1) {
            _check();
            if (entry == 0) { continue; }
            Require((entry & ~(Copied | OffsetMask)) == 0 && (entry & OffsetMask) != 0, "Invalid QCOW2 L1 entry.");
            long table = checked((long)(entry & OffsetMask));
            CheckClusterRange(table, _clusterBytes);
            Claim(table, _clusterBytes, claimed);
            }
        for (int first = 0; first < _l1.Length; first++) {
            ulong entry = _l1[first];
            if (entry == 0) { continue; }
            long table = (long)(entry & OffsetMask);
            LoadL2(table);
            for (int second = 0; second < _l2Entries; second++) {
                if ((second & 4095) == 0) { _check(); }
                ulong descriptor = U64(_l2Cache, second * 8);
                ValidateDescriptor(descriptor);
                long data = (long)(descriptor & OffsetMask);
                if (data == 0) { continue; }
                CheckClusterRange(data, _clusterBytes);
                Claim(data, _clusterBytes, claimed);
                }
            }
        foreach (long cluster in claimed) {
            _check();
            Require(ReferenceCount(cluster) == 1, "QCOW2 shared or unreferenced metadata/data is unsupported; refcounts must be consistent and unique.");
            }
        }

    private void Claim(long offset, long length, HashSet<long> claimed) {
        for (long position = offset; position < offset + length; position += _clusterBytes) {
            Require(claimed.Count < 1048576 && claimed.Add(position / _clusterBytes), "QCOW2 allocations overlap or exceed the one-million-cluster limit.");
            }
        }

    private void ValidateDescriptor(ulong descriptor) {
        Require((descriptor & Compressed) == 0, "Compressed QCOW2 clusters are unsupported by this editable profile.");
        ulong flags = Copied | OffsetMask | (_version == 3 ? 1UL : 0UL);
        Require((descriptor & ~flags) == 0, "QCOW2 L2 entry has unsupported reserved bits.");
        Require((descriptor & OffsetMask) != 0 || (descriptor & Copied) == 0, "Invalid unallocated QCOW2 descriptor.");
        }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => _writable;
    public override long Length => _length;
    public override long Position { get => _position; set { ArgumentOutOfRangeException.ThrowIfNegative(value); _position = value; } }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer) {
        int total = 0;
        while (total < buffer.Length && _position < _length) {
            _check();
            int within = (int)(_position % _clusterBytes);
            int count = (int)Math.Min(Math.Min(buffer.Length - total, _clusterBytes - within), _length - _position);
            ulong descriptor = GetDescriptor(_position, false, out _);
            long physical = (long)(descriptor & OffsetMask);
            if (physical == 0 || (descriptor & 1) != 0) { buffer.Slice(total, count).Clear(); }
            else { ReadPhysical(physical + within, buffer.Slice(total, count)); }
            _position += count; total += count;
            }
        return total;
        }
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer) {
        Require(_writable && _position <= _length - buffer.Length, "QCOW2 write exceeds the writable virtual disk.");
        int total = 0;
        while (total < buffer.Length) {
            _check();
            int within = (int)(_position % _clusterBytes);
            int count = Math.Min(buffer.Length - total, _clusterBytes - within);
            ulong descriptor = GetDescriptor(_position, true, out long descriptorOffset);
            long physical = (long)(descriptor & OffsetMask);
            if (physical == 0) { physical = AllocateCluster(); }
            else if ((descriptor & 1) != 0) { WritePhysical(physical, new byte[_clusterBytes]); }
            if (descriptor != ((ulong)physical | Copied)) {
                Write64(descriptorOffset, (ulong)physical | Copied);
                _l2CacheOffset = -1;
                }
            WritePhysical(physical + within, buffer.Slice(total, count));
            _position += count; total += count;
            }
        }

    private ulong GetDescriptor(long position, bool allocate, out long descriptorOffset) {
        long cluster = position / _clusterBytes;
        int first = checked((int)(cluster / _l2Entries));
        int second = (int)(cluster % _l2Entries);
        long table = (long)(_l1[first] & OffsetMask);
        if (table == 0 && allocate) {
            table = AllocateCluster();
            _l1[first] = (ulong)table | Copied;
            Write64(_l1Offset + first * 8L, _l1[first]);
            }
        descriptorOffset = table + second * 8L;
        if (table == 0) { return 0; }
        LoadL2(table);
        return U64(_l2Cache, second * 8);
        }

    private long AllocateCluster() {
        while (true) {
            _check();
            long offset = RoundClusters(_file.Length);
            Require(offset / _clusterBytes < 1048576, "QCOW2 physical allocation exceeds the one-million-cluster limit.");
            long cluster = offset / _clusterBytes;
            int block = checked((int)(cluster / (_clusterBytes / 2)));
            Require(block < _refTable.Length, "QCOW2 refcount table capacity exhausted; automatic table relocation is unsupported.");
            if (_refTable[block] == 0) {
                // This new refcount block accounts for itself, then the next loop
                // allocates the requested cluster under a now-existing block.
                AppendZeroCluster(offset);
                _refTable[block] = (ulong)offset;
                Write64(_refTableOffset + block * 8L, (ulong)offset);
                SetReferenceCount(cluster, 1);
                continue;
                }
            AppendZeroCluster(offset);
            SetReferenceCount(cluster, 1);
            return offset;
            }
        }

    private void AppendZeroCluster(long offset) {
        _file.SetLength(checked(offset + _clusterBytes));
        WritePhysical(offset, new byte[_clusterBytes]);
        }

    private ushort ReferenceCount(long cluster) {
        int block = checked((int)(cluster / (_clusterBytes / 2)));
        if (block >= _refTable.Length || _refTable[block] == 0) { return 0; }
        long table = checked((long)_refTable[block]);
        if (_refCacheOffset != table) { ReadPhysical(table, _refCache); _refCacheOffset = table; }
        return BinaryPrimitives.ReadUInt16BigEndian(_refCache.AsSpan((int)(cluster % (_clusterBytes / 2)) * 2, 2));
        }

    private void SetReferenceCount(long cluster, ushort value) {
        int block = checked((int)(cluster / (_clusterBytes / 2)));
        long table = checked((long)_refTable[block]);
        Require(table != 0, "Missing QCOW2 refcount block.");
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        WritePhysical(table + cluster % (_clusterBytes / 2) * 2, bytes);
        _refCacheOffset = -1;
        }

    private void LoadL2(long offset) {
        if (_l2CacheOffset != offset) { ReadPhysical(offset, _l2Cache); _l2CacheOffset = offset; }
        }
    private long RoundClusters(long value) => checked((value + _clusterBytes - 1) / _clusterBytes * _clusterBytes);
    private void CheckClusterRange(long offset, long length) {
        Require(offset >= _clusterBytes && offset % _clusterBytes == 0 && length > 0 && offset <= _file.Length - length, "QCOW2 metadata/data range is outside its container.");
        }
    private ulong[] ReadTable(long offset, int entries) {
        byte[] bytes = ReadPhysical(offset, checked(entries * 8));
        ulong[] table = new ulong[entries];
        for (int index = 0; index < entries; index++) { table[index] = U64(bytes, index * 8); }
        return table;
        }
    private byte[] ReadPhysical(long offset, int count) {
        byte[] buffer = new byte[count]; ReadPhysical(offset, buffer); return buffer;
        }
    private void ReadPhysical(long offset, Span<byte> buffer) {
        Require(offset >= 0 && offset <= _file.Length - buffer.Length, "QCOW2 read exceeds physical container bounds.");
        _check(); _file.Position = offset; _file.ReadExactly(buffer);
        }
    private void WritePhysical(long offset, ReadOnlySpan<byte> buffer) {
        Require(_writable && offset >= 0 && offset <= _file.Length - buffer.Length, "QCOW2 write exceeds physical container bounds.");
        _check(); _file.Position = offset; _file.Write(buffer);
        }
    private void Write64(long offset, ulong value) {
        Span<byte> bytes = stackalloc byte[8]; BinaryPrimitives.WriteUInt64BigEndian(bytes, value); WritePhysical(offset, bytes);
        }
    private static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
    private static ulong U64(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(offset, 8));
    private static void Require(bool condition, string message) { if (!condition) { throw new InvalidDataException(message); } }
    public override long Seek(long offset, SeekOrigin origin) {
        Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => checked(_position + offset), SeekOrigin.End => checked(_length + offset), _ => throw new ArgumentOutOfRangeException(nameof(origin)) };
        return Position;
        }
    public override void Flush() => _file.Flush();
    public override void SetLength(long value) => throw new NotSupportedException("QCOW2 virtual resizing is unsupported.");

    internal static void Create(Stream file, long virtualBytes, Action check) {
        const int clusterBytes = 65536;
        Require(file.CanWrite && file.CanSeek && virtualBytes >= 512 && virtualBytes % 512 == 0 && virtualBytes <= 2L * 1024 * 1024 * 1024 * 1024,
            "Invalid new QCOW2 virtual capacity.");
        int l1Entries = checked((int)((virtualBytes + clusterBytes * (clusterBytes / 8L) - 1) / (clusterBytes * (clusterBytes / 8L))));
        int l1Clusters = (l1Entries * 8 + clusterBytes - 1) / clusterBytes;
        int physicalClusters = 3 + l1Clusters;
        file.SetLength((long)physicalClusters * clusterBytes);
        byte[] zero = new byte[clusterBytes];
        for (int cluster = 0; cluster < physicalClusters; cluster++) { check(); file.Position = (long)cluster * clusterBytes; file.Write(zero); }
        byte[] header = new byte[104];
        header[0] = 0x51; header[1] = 0x46; header[2] = 0x49; header[3] = 0xfb;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 3);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(20), 16);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(24), (ulong)virtualBytes);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(36), (uint)l1Entries);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(40), 3UL * clusterBytes);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(48), clusterBytes);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(56), 1);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(96), 4);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(100), 104);
        file.Position = 0; file.Write(header);
        byte[] pointer = new byte[8]; BinaryPrimitives.WriteUInt64BigEndian(pointer, 2UL * clusterBytes);
        file.Position = clusterBytes; file.Write(pointer);
        byte[] refs = new byte[physicalClusters * 2];
        for (int cluster = 0; cluster < physicalClusters; cluster++) { BinaryPrimitives.WriteUInt16BigEndian(refs.AsSpan(cluster * 2), 1); }
        file.Position = 2 * clusterBytes; file.Write(refs); file.Flush();
        }
    }
