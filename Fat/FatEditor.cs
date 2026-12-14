namespace MnxDisk.Fat;

internal sealed partial class FatVolume {
    internal void AddDirectory(string path) {
        path = Normalize(path);
        if (_entries.TryGetValue(path, out FatEntry? existing)) {
            Require(existing.IsDirectory, "A file occupies the requested FAT directory.");
            return;
            }
        string parent = EnsureParent(path);
        string component = path[(path.LastIndexOf('/') + 1)..];
        string canonical = parent.Length == 0 ? component : parent + "/" + component;
        uint cluster = Allocate(1)[0];
        uint parentCluster = DirectoryCluster(parent);
        byte[] dot = NewRecord(System.Text.Encoding.ASCII.GetBytes(".          "), true, cluster, 0);
        byte[] dotdot = NewRecord(System.Text.Encoding.ASCII.GetBytes("..         "), true, parent.Length == 0 ? 0 : parentCluster, 0);
        WriteAt(ClusterOffset(cluster), dot);
        WriteAt(ClusterOffset(cluster) + 32, dotdot);
        FatEntry entry = InsertRecord(canonical, parent, component, true, cluster, 0);
        _entries.Add(canonical, entry);
        }

    internal void AddFile(string path, Stream source, long length, bool overwrite = false) {
        path = Normalize(path);
        Require(length is >= 0 and <= uint.MaxValue && source.CanRead, "FAT files require a readable source and a 32-bit length.");
        FatEntry? old = _entries.GetValueOrDefault(path);
        Require(old == null || overwrite && !old.IsDirectory, "The FAT entry already exists or is a directory.");
        string parent = EnsureParent(path);
        string component = path[(path.LastIndexOf('/') + 1)..];
        string canonical = old?.Path ?? (parent.Length == 0 ? component : parent + "/" + component);
        if (old != null) { FreeChain(old.FirstCluster); }
        int required = checked((int)((length + _clusterBytes - 1) / _clusterBytes));
        List<uint> clusters = Allocate(required);
        byte[] buffer = new byte[Math.Min(_clusterBytes, 128 * 1024)];
        long remaining = length;
        foreach (uint cluster in clusters) {
            long target = ClusterOffset(cluster);
            for (int offset = 0; offset < _clusterBytes && remaining > 0; offset += buffer.Length) {
                _check();
                int count = (int)Math.Min(Math.Min(buffer.Length, _clusterBytes - offset), remaining);
                source.ReadExactly(buffer.AsSpan(0, count));
                WriteAt(target + offset, buffer.AsSpan(0, count));
                remaining -= count;
                }
            }
        Require(remaining == 0 && source.ReadByte() == -1, "The FAT source changed or differs from its declared length.");
        uint first = clusters.Count == 0 ? 0 : clusters[0];
        if (old != null) {
            byte[] record = ReadAt(old.RecordOffset, 32);
            SetRecordData(record, first, (uint)length);
            record[11] |= 0x20;
            SetModified(record);
            WriteAt(old.RecordOffset, record);
            _entries[canonical] = old with { Length = length, FirstCluster = first };
            }
        else {
            FatEntry entry = InsertRecord(canonical, parent, component, false, first, length);
            _entries.Add(canonical, entry);
            }
        }

    internal void Remove(string path) {
        FatEntry selected = Find(path);
        List<FatEntry> removed = _entries.Values.Where(entry => entry.Path.Equals(selected.Path, StringComparison.OrdinalIgnoreCase) ||
            entry.Path.StartsWith(selected.Path + "/", StringComparison.OrdinalIgnoreCase)).OrderByDescending(entry => entry.Path.Length).ToList();
        foreach (FatEntry entry in removed) {
            _check();
            FreeChain(entry.FirstCluster);
            foreach (long offset in entry.NameOffsets) { WriteAt(offset, new byte[] { 0xe5 }); }
            _entries.Remove(entry.Path);
            }
        }

    internal void Flush() {
        if (_fatChanged) {
            for (int table = 0; table < _fatCount; table++) {
                if (!_mirrored && table != _activeFat) { continue; }
                for (int offset = 0; offset < _fat.Length; offset += 128 * 1024) {
                    _check();
                    int count = Math.Min(128 * 1024, _fat.Length - offset);
                    WriteAt(((long)_reservedSectors + table * _fatSectors) * _sectorBytes + offset, _fat.AsSpan(offset, count));
                    }
                }
            if (_bits == 32) {
                UpdateFsInfo(_fsInfoSector);
                if (_backupBootSector > 0 && _backupBootSector < _reservedSectors) {
                    UpdateFsInfo(_backupBootSector + _fsInfoSector);
                    }
                }
            _fatChanged = false;
            }
        _disk.Flush();
        }

    private void UpdateFsInfo(int sector) {
        if (sector <= 0 || sector >= _reservedSectors) { return; }
        byte[] info = ReadAt((long)sector * _sectorBytes, 512);
        if (U32(info, 0) != 0x41615252 || U32(info, 484) != 0x61417272 || U32(info, 508) != 0xaa550000) { return; }
        // Unknown is valid and avoids preserving an obsolete free-space hint.
        Put32(info, 488, uint.MaxValue);
        Put32(info, 492, uint.MaxValue);
        WriteAt((long)sector * _sectorBytes, info);
        }

    private string EnsureParent(string path) {
        string parent = Parent(path);
        if (parent.Length == 0) { return ""; }
        if (!_entries.ContainsKey(parent)) { AddDirectory(parent); }
        FatEntry entry = Find(parent);
        Require(entry.IsDirectory, "A file occupies the FAT parent directory.");
        return entry.Path;
        }

    private uint DirectoryCluster(string path) => path.Length == 0 ? _rootCluster : Find(path).FirstCluster;

    private FatEntry InsertRecord(string path, string parent, string component, bool directory, uint cluster, long length) {
        Require(_entries.Count < MaximumEntries, "FAT entry count exceeds the host listing limit.");
        byte[] alias = UniqueShortName(parent, component);
        List<byte[]> records = LongNameRecords(component, alias);
        records.Add(NewRecord(alias, directory, cluster, (uint)length));
        List<long> slots = FindFreeSlots(DirectoryCluster(parent), records.Count);
        for (int index = 0; index < records.Count; index++) { WriteAt(slots[index], records[index]); }
        return new FatEntry(path, directory, directory ? 0 : length) {
            FirstCluster = cluster, RecordOffset = slots[^1], NameOffsets = slots.ToArray(), ShortName = alias
            };
        }

    private List<long> FindFreeSlots(uint directory, int count) {
        while (true) {
            List<uint> chain = Chain(directory);
            List<long> slots = DirectorySlots(directory, chain);
            List<long> available = new List<long>();
            bool ended = false;
            for (int index = 0; index < slots.Count; index++) {
                byte marker = ReadAt(slots[index], 1)[0];
                ended |= marker == 0;
                if (ended || marker == 0xe5) { available.Add(slots[index]); }
                else { available.Clear(); }
                if (available.Count == count) {
                    if (ended && index + 1 < slots.Count) { WriteAt(slots[index + 1], new byte[] { 0 }); }
                    return available;
                    }
                }
            Require(directory != 0, "The fixed FAT12/16 root directory is full.");
            Require(slots.Count * 32L + _clusterBytes <= MaximumDirectoryBytes, "FAT directory exceeds the bounded size.");
            uint next = Allocate(1)[0];
            SetFat(chain[^1], next);
            }
        }

    private List<uint> Allocate(int count) {
        Require(count >= 0 && count <= _clusterCount, "FAT allocation exceeds volume bounds.");
        List<uint> result = new List<uint>(count);
        uint candidate = _allocationHint;
        int searched = 0;
        while (result.Count < count && searched < _clusterCount) {
            _check();
            if (!ValidCluster(candidate)) { candidate = 2; }
            if (GetFat(candidate) == 0) { result.Add(candidate); }
            candidate++;
            searched++;
            }
        if (result.Count != count) { throw new IOException("The FAT volume has insufficient free clusters."); }
        _allocationHint = candidate;
        byte[] zeros = new byte[Math.Min(_clusterBytes, 128 * 1024)];
        for (int index = 0; index < result.Count; index++) {
            SetFat(result[index], index + 1 < result.Count ? result[index + 1] : EndMarker());
            for (int offset = 0; offset < _clusterBytes; offset += zeros.Length) {
                WriteAt(ClusterOffset(result[index]) + offset, zeros.AsSpan(0, Math.Min(zeros.Length, _clusterBytes - offset)));
                }
            }
        return result;
        }

    private void FreeChain(uint first) {
        foreach (uint cluster in Chain(first)) {
            SetFat(cluster, 0);
            _allocationHint = Math.Min(_allocationHint, cluster);
            }
        }

    private uint EndMarker() => _bits == 12 ? 0xfffU : _bits == 16 ? 0xffffU : 0x0fffffffU;

    private void SetFat(uint cluster, uint value) {
        Require(ValidCluster(cluster), "Attempt to alter a reserved FAT entry.");
        if (_bits == 12) {
            int offset = checked((int)(cluster + cluster / 2));
            ushort original = U16(_fat, offset);
            Put16(_fat, offset, (ushort)((cluster & 1) == 0 ? ((uint)original & 0xf000U) | (value & 0xfff) : ((uint)original & 15U) | ((value & 0xfff) << 4)));
            }
        else if (_bits == 16) { Put16(_fat, checked((int)cluster * 2), (ushort)value); }
        else {
            int offset = checked((int)cluster * 4);
            Put32(_fat, offset, (U32(_fat, offset) & 0xf0000000) | (value & 0x0fffffff));
            }
        _fatChanged = true;
        }

    private byte[] NewRecord(byte[] alias, bool directory, uint cluster, uint length) {
        byte[] record = new byte[32];
        alias.CopyTo(record, 0);
        record[11] = directory ? (byte)0x10 : (byte)0x20;
        SetRecordData(record, cluster, length);
        SetModified(record);
        record.AsSpan(22, 4).CopyTo(record.AsSpan(14, 4));
        record.AsSpan(24, 2).CopyTo(record.AsSpan(18, 2));
        return record;
        }

    private void SetRecordData(byte[] record, uint cluster, uint length) {
        Put16(record, 26, (ushort)cluster);
        if (_bits == 32) { Put16(record, 20, (ushort)(cluster >> 16)); }
        Put32(record, 28, length);
        }

    private static void SetModified(byte[] record) {
        DateTime now = DateTime.Now;
        int year = Math.Clamp(now.Year, 1980, 2107);
        Put16(record, 22, (ushort)(now.Hour << 11 | now.Minute << 5 | now.Second / 2));
        Put16(record, 24, (ushort)((year - 1980) << 9 | now.Month << 5 | now.Day));
        }
    }
