# Internal FAT disk core

Vendored source, namespace `MnxDisk.Fat`, no package/native dependencies.

- `FatVolume.Open(Stream disk, long offset, long length, Action check)` opens a caller-owned seekable stream and validates FAT12/16/32 geometry, mirrors, directory tree, chains and cross-links.
- `Entries` yields `FatEntry(Path, IsDirectory, Length)`; paths are case-insensitive, relative and slash-separated.
- `OpenRead(path)` returns a bounded seekable file stream without temporary extraction.
- `AddFile(path, source, length, overwrite = false)`, `AddDirectory(path)`, `Remove(path)` edit the supplied writable stream; remove is recursive. Call `Flush()` when finished. Adding files creates missing parents. Inputs and disk must not alias.
- `FatVolume.Format(disk, offset, length, check, label = "MNX DISK", preferredFatBits = 0)` formats the selected volume metadata in an already sized stream. Auto selects FAT12 through 4 MiB, FAT16 through 512 MiB, FAT32 above; explicit 12/16/32 supported where geometry allows.
- `FatDisk.OpenVolumes(disk, check)` detects an unpartitioned FAT volume or FAT volumes within MBR/extended/GPT partitions; returns `FatPartition(Name, Offset, Length, Volume)`. Name is empty for superfloppy and `partitionN` otherwise. Unsupported partitions are omitted from the file catalogue but preserved byte-for-byte by staged container editing; no raw partition pseudo-files are substituted. A disk with no supported filesystem is rejected.

The caller must use a staged copy and discard it after any exception/cancellation. Individual editing methods are not transactions. They preserve existing filesystem geometry and unrelated directory records, data, boot regions, FAT reserved bits and partitions. FAT FSInfo free-space hints become unknown after edits, as specified. Native filesystem mutations need no mounting or external processes. The stream and synchronization lifetime remain caller-owned.

Limits: 4,194,304 clusters, 32 MiB FAT table, 16 MiB per directory, 250,000 entries, 128 directory depth, 4,096 path characters, 255 per component, 32-bit file sizes. Standard FAT12/16/32 only: no exFAT/FATX, encryption, permissions, hard links, or allocation repair. Invalid/cross-linked/cyclic volumes and disagreeing mirrored FATs are rejected. Short names use CP437; VFAT names preserve UTF-16. New entries carry unique ASCII 8.3 aliases plus VFAT long names. FAT timestamps have local-time/two-second semantics. Non-FAT partitions remain unexposed but intact. GPT uses 512-byte logical sectors and validates primary header/table CRC; it preserves the backup metadata rather than reconstructing it.

Primary format reference: [Microsoft FAT specification](https://www.scs.stanford.edu/~zyedidia/docs/_other/fat.pdf).
