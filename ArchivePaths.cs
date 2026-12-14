namespace DiskPlugin;

internal static class ArchivePaths {
    internal static StringComparer DiskComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static string Entry(string? path) {
        if (string.IsNullOrEmpty(path) || path.Length > PluginProtocol.MaxPathCharacters) {
            throw new InvalidDataException("A archive entry path is empty or too long.");
            }
        string normalized = path.Replace('\\', '/');
        if (normalized.Any(character => char.IsControl(character) || character == ':')) {
            throw new InvalidDataException("The archive entry contains an invalid filename character.");
            }
        string[] parts = normalized.Split('/');
        if (parts.Length > PluginProtocol.MaxPathDepth) {
            throw new InvalidDataException("A archive entry contains too many directory levels.");
            }
        foreach (string part in parts) {
            if (part is "" or "." or ".." || part.Length > PluginProtocol.MaxPathComponent) {
                throw new InvalidDataException("The archive entry has an unsafe relative path: " + path);
                }
            }
        return normalized;
        }

    internal static string AbsoluteFile(string? path) {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) {
            throw new InvalidDataException("An absolute file path is required.");
            }
        string absolute = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetDirectoryName(absolute) is null) {
            throw new InvalidDataException("A file path cannot be a filesystem root.");
            }
        if (OperatingSystem.IsWindows()) {
            CheckWindowsPath(absolute);
            }
        return absolute;
        }

    private static void CheckWindowsPath(string path) {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)) {
            throw new InvalidDataException("Windows device namespace paths are unsupported.");
            }
        string root = Path.GetPathRoot(path)!;
        foreach (string part in path[root.Length..].Split(Path.DirectorySeparatorChar)) {
            string stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (part.Length == 0 || part.Contains(':') || part.EndsWith(' ') || part.EndsWith('.')
                || stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
                || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                    && stem[3] is >= '0' and <= '9' or '¹' or '²' or '³')) {
                throw new InvalidDataException("The output path contains a reserved Windows name: " + part);
                }
            }
        }

    internal static void CheckFile(string path) {
        FileAttributes attributes = Inspect(path) ?? throw new FileNotFoundException("The file was not found.", path);
        if ((attributes & FileAttributes.Directory) != 0) {
            throw new IOException("The file is a directory: " + path);
            }
        }

    internal static void CheckOutput(string path, bool overwrite) {
        FileAttributes? attributes = Inspect(path);
        if (attributes.HasValue && (!overwrite || (attributes.Value & FileAttributes.Directory) != 0)) {
            throw new IOException("The destination already exists: " + path);
            }
        }

    internal static FileAttributes? Inspect(string path) {
        // Check parents as well as the leaf so a directory link cannot redirect writes.
        FileAttributes? leaf = null;
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current)) {
            try {
                FileAttributes attributes = File.GetAttributes(current);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) {
                    throw new IOException("The path is a link or device: " + current);
                    }
                if (current == path) {
                    leaf = attributes;
                    }
                else if ((attributes & FileAttributes.Directory) == 0) {
                    throw new IOException("A parent path is not a directory: " + current);
                    }
                }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            }
        return leaf;
        }
    }
