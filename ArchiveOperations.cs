namespace DiskPlugin;

internal static class ArchiveOperations {
    internal static PluginResponse Run(PluginRequest request, Cancellation cancellation) {
        string path = ArchivePaths.AbsoluteFile(request.ArchivePath);
        if (request.Operation == "open" || request.Operation == "extract") {
            using ArchiveSession archive = new ArchiveSession(path, cancellation.Check);
            if (request.Operation == "open") {
                return archive.Listing();
                }
            Extract(archive, path, request, cancellation.Check);
            return new PluginResponse();
            }
        if (request.Operation is "create" or "add" or "replace" or "delete") {
            return ArchiveEditor.Apply(request, path, cancellation.Check);
            }
        throw new NotSupportedException("Unknown disk archive operation.");
        }

    internal static EntryReader OpenEntryStream(PluginRequest request, Cancellation cancellation) {
        RequestCancellation scope = new RequestCancellation { Current = cancellation };
        ArchiveSession session = new ArchiveSession(ArchivePaths.AbsoluteFile(request.ArchivePath), scope.Check);
        try {
            Member member = FindFile(session, request);
            return new EntryReader(session, member, scope);
            }
        catch {
            session.Dispose();
            throw;
            }
        finally {
            scope.Current = default;
            }
        }

    private static Member FindFile(ArchiveSession session, PluginRequest request) {
        Member member = session.Find(request.EntryPath);
        if (member.IsDirectory || request.EntrySize != member.Length) {
            throw new IOException("The selected member is a directory or its size has changed. Reopen the archive.");
            }
        return member;
        }

    internal static void ReadEntry(PluginRequest request, Stream output, int count, Cancellation cancellation) {
        using ArchiveSession session = new ArchiveSession(ArchivePaths.AbsoluteFile(request.ArchivePath), cancellation.Check);
        Member member = FindFile(session, request);
        if (count > member.Length) {
            throw new EndOfStreamException();
            }
        using Stream input = member.OpenRead();
        CopyMember(input, output, count, member.Length, cancellation.Check);
        }

    private static void CopyMember(Stream input, Stream output, long count, long memberLength, Action check) {
        Streams.CopyExactly(input, output, count, check);
        if (count == memberLength && input.ReadByte() != -1) {
            throw new InvalidDataException("The decoder returned more data than the archive declares.");
            }
        }

    private static void Extract(ArchiveSession archive, string path, PluginRequest request, Action check) {
        PluginOutput[] outputs = request.Outputs ?? throw new InvalidDataException("Missing extraction outputs.");
        HashSet<string> destinations = new(ArchivePaths.DiskComparer);
        foreach (PluginOutput output in outputs) {
            check();
            string target = ArchivePaths.AbsoluteFile(output.Destination);
            Member member = archive.Find(output.EntryPath);
            if (member.IsDirectory != output.IsDirectory || !destinations.Add(target) || ArchivePaths.DiskComparer.Equals(path, target)) {
                throw new IOException("Conflicting extraction destination or member type: " + target);
                }
            FileAttributes? attributes = ArchivePaths.Inspect(target);
            if (member.IsDirectory) {
                if (attributes.HasValue && !attributes.Value.HasFlag(FileAttributes.Directory)) {
                    throw new IOException("A file occupies the destination directory: " + target);
                    }
                continue;
                }
            ArchivePaths.CheckOutput(target, request.Overwrite);
            }
        foreach (PluginOutput output in outputs) {
            check();
            string target = ArchivePaths.AbsoluteFile(output.Destination);
            Member member = archive.Find(output.EntryPath);
            ArchivePaths.Inspect(target);
            if (member.IsDirectory) {
                Directory.CreateDirectory(target);
                continue;
                }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // Commit only after successful decode; an existing destination survives cancellation.
            using PendingFile stage = new PendingFile(target);
            using (Stream input = member.OpenRead()) {
                CopyMember(input, stage.Output, member.Length, member.Length, check);
                }
            stage.Finish();
            check();
            stage.Commit(request.Overwrite);
            }
        }
    }
