# QCOW2 / RAW FAT filesystem provider

Independent MNX archive plugin **1.0.0**, native ABI 1, supported hosts
**3.0.0–3.0.999**. The single `ext.format.hdd.qcow2-raw.mnxp` exposes actual
FAT files and folders inside QCOW2 and raw virtual disks. Operations include
open/browse, bounded in-memory read, seekable entry streams, extract, create,
add, replace, and recursive delete. It does not expose raw partition blobs as
an alternative to filesystem browsing.

`.qcow2` and `.qcow` are recognized by `QFI\xfb`; only QCOW2 versions 2 and 3
are implemented (the `.qcow` suffix does not imply support for QCOW version 1).
`.raw` and `.img` support unpartitioned FAT or MBR/GPT disks containing FAT.
Raw boot signatures are candidate matches only; the filesystem is checked on
open. When multiple installed disk plugins claim the raw signature, the host
must select a compatible candidate by extension/open validation.

## QCOW2 profile

The C# `Qcow2Stream` implements standard L1/L2 virtual-to-physical mapping,
unallocated and v3 zero clusters, 16-bit refcounts, and sparse cluster allocation.
Writes allocate missing L2/data/refcount blocks at the end of the staging
container and update the corresponding entries and refcounts. Existing unique
clusters can be updated in place within that staging copy. The library follows
[QEMU's QCOW2 format specification](https://www.qemu.org/docs/master/interop/qcow2.html).
It calls no qemu process at runtime.

Supported editable profile:

- Standalone v2/v3 images with 512-byte through 2 MiB clusters and 16-bit
  reference counts; clean standard L2 tables; no internal snapshots.
- Uncompressed, uniquely referenced allocated data and metadata clusters.
  All declared mappings and their refcounts are checked when opened.
- Virtual capacity up to 2 TiB, at most 1,048,576 referenced/allocated physical
  clusters, at most 32 MiB L1 and 8 MiB refcount tables.
- Existing refcount-table coverage must accommodate new allocations. Automatic
  refcount-table relocation, virtual resizing, and compaction are not implemented.

Backing chains, encryption, internal snapshots, dirty/corrupt feature flags,
external data files, extended L2 entries, alternate compression, compressed
clusters, shared cluster mappings, non-16-bit refcounts, and auto-clear/bitmap
metadata are **rejected**, not dropped or silently flattened. A final allocated
cluster must be completely present in the physical file. Unknown compatible
header extensions are preserved in the full staging copy; extensions requiring
unsupported backing/encryption/bitmap/external semantics are rejected.

New `.qcow2`/`.qcow` images are v3 with 64 KiB clusters and a sparse **128 MiB
FAT16** virtual disk. New `.raw`/`.img` images have the same unpartitioned FAT16
capacity. The archive request ABI has no capacity selector; these are data disks
without an installed bootloader. Existing supported QCOW2 versions and disk
geometry are preserved by edits.

## Filesystems and safe edits

The vendored [FAT core](Fat/README.md) implements FAT12/16/32, VFAT long names,
CP437 short names, bounded seekable file streams, case-insensitive paths,
allocation, FAT mirrors, directory growth, and recursive delete. Unpartitioned
volumes list files directly; MBR/extended/GPT volumes list them under
`partitionN`. Non-FAT partitions are preserved but their files are not exposed;
a disk with no supported FAT filesystem is rejected. NTFS, exFAT, FATX, Unix
filesystems, and allocation repair are outside this implementation.

Edits preserve physical container metadata and every unrelated virtual region
by copying the existing image to a private staging file, editing only the
chosen FAT filesystem, reopening its catalogue for validation, and committing
with an atomic replacement. Errors, insufficient space, incompatible versions,
or cancellation discard the staging file and preserve the original. No mounts,
external processes, whole-image memory buffering, or temporary preview files
are used. The stage needs space for the physical image plus new allocations.

FAT limits: 4,194,304 clusters; 32 MiB FAT table; 16 MiB directory;
250,000 entries; 128 levels; 4,096 path characters; 255 per component;
32-bit file sizes. Broken mirrors, cross-links, cycles, unsafe names, or invalid
geometry are rejected. FAT timestamps use local time/two-second precision.
GPT uses 512-byte sectors and checks primary header/table CRC; existing backup
metadata is preserved. See the shared core README for the exact API and policy.

## Native contract and builds

The descriptor and all operational requests validate the host/plugin release
ranges in both directions. Checked-in `PluginProtocol.cs`, `NativeExports.cs`,
and `include/mnx_plugin.h` follow the existing archive ABI, including bounded
read and open/read-at/close streams. Current-call cancellation is checked during
I/O and allocation loops. Entry handles retain the disk session until closed.

```sh
./build.sh
```

Linux output:
`../MNX_Builds/ext.format.hdd.qcow2-raw/linux-x64/ext.format.hdd.qcow2-raw.mnxp`.
The optional first argument selects another output directory. It is a single
NativeAOT artifact using internal C# plus the BCL, without a separate filesystem
or QCOW library. Normal operating-system runtime libraries remain dependencies.

Use `./build.ps1` in a Windows .NET 10 NativeAOT environment for Windows x64.
The shared native target uses an explicit x86-64-v3/AVX2 baseline and renames
the native library to `.mnxp`. Windows builds and runtime are unverified.

After building this and `ext.format.disk.floppy`, run the one consolidated
smoke at `../ext.format.disk.floppy/tests/smoke.py`. It passed native file CRUD,
bounded/range reads and extraction, foreign FAT32 input, mtools byte checks,
qemu-img check/conversion of created QCOW2, and original preservation on failed
edits. These checks use only temporary regular files. Existing foreign QCOW2
variants beyond this authored standard profile were not exhaustively tested.

License: GPL-3.0-only, matching reused MNX archive request/entry/staging code.

## Host compatibility and build numbering

This revision targets MNXArchiver **3.1** and `mnx` **1.4** (host contract 3.1). `mnxi` does not load archive modules. Release 1.1.0 uses an automatically incremented fourth version component from `BuildNumber.txt`; the native descriptor reports that exact assembly version. A normal project build or publish reserves a new counter. Set `PluginBuildNumber` explicitly only when reproducing an already reserved release across platforms.
