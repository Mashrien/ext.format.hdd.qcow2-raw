using System.Text;

namespace MnxDisk.Fat;

internal sealed partial class FatVolume {
    private static readonly int[] LongCharacterOffsets = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
    // The original IBM PC OEM alphabet; LFN names preserve UTF-16 directly.
    private const string OemHigh = "ÇüéâäàåçêëèïîìÄÅÉæÆôöòûùÿÖÜ¢£¥₧ƒáíóúñÑªº¿⌐¬½¼¡«»░▒▓│┤╡╢╖╕╣║╗╝╜╛┐└┴┬├─┼╞╟╚╔╩╦╠═╬╧╨╤╥╙╘╒╓╫╪┘┌█▄▌▐▀αßΓπΣσµτΦΘΩδ∞φε∩≡±≥≤⌠⌡÷≈°∙·√ⁿ²■ ";

    private static string DecodeShortName(byte[] record) {
        string name = DecodeOem(record.AsSpan(0, 8)).TrimEnd(' ');
        string extension = DecodeOem(record.AsSpan(8, 3)).TrimEnd(' ');
        if ((record[12] & 8) != 0) { name = name.ToLowerInvariant(); }
        if ((record[12] & 16) != 0) { extension = extension.ToLowerInvariant(); }
        return extension.Length == 0 ? name : name + "." + extension;
        }

    private static string DecodeOem(ReadOnlySpan<byte> bytes) {
        StringBuilder value = new StringBuilder(bytes.Length);
        for (int index = 0; index < bytes.Length; index++) {
            byte character = bytes[index];
            if (index == 0 && character == 5) { character = 0xe5; }
            value.Append(character < 128 ? (char)character : OemHigh[character - 128]);
            }
        return value.ToString();
        }

    private static string DecodeLongName(List<byte[]> records, byte[] shortName) {
        int count = records.Count;
        Require(records[0][0] == (count | 0x40), "Invalid VFAT long-name sequence.");
        byte checksum = NameChecksum(shortName);
        char[] characters = new char[count * 13];
        for (int index = 0; index < count; index++) {
            byte[] record = records[index];
            int ordinal = count - index;
            Require(record[0] == (ordinal | (index == 0 ? 0x40 : 0)) && record[12] == 0 && record[13] == checksum && U16(record, 26) == 0,
                "Invalid VFAT long-name checksum or record.");
            for (int character = 0; character < 13; character++) {
                characters[(ordinal - 1) * 13 + character] = (char)U16(record, LongCharacterOffsets[character]);
                }
            }
        int length = Array.IndexOf(characters, '\0');
        if (length < 0) { length = characters.Length; }
        Require(length is > 0 and <= 255, "Invalid VFAT long-name length.");
        for (int index = length + 1; index < characters.Length; index++) {
            Require(characters[index] == '\uffff', "Invalid VFAT long-name padding.");
            }
        return new string(characters, 0, length);
        }

    private static byte NameChecksum(ReadOnlySpan<byte> name) {
        byte checksum = 0;
        foreach (byte value in name) { checksum = unchecked((byte)(((checksum & 1) << 7) + (checksum >> 1) + value)); }
        return checksum;
        }

    private byte[] UniqueShortName(string parent, string component) {
        HashSet<string> existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (FatEntry entry in _entries.Values) {
            if (Parent(entry.Path) == parent) { existing.Add(Convert.ToHexString(entry.ShortName)); }
            }
        int dot = component.LastIndexOf('.');
        string name = dot > 0 ? component[..dot] : component;
        string extension = dot > 0 ? component[(dot + 1)..] : "";
        string safeName = SafeAlias(name);
        string safeExtension = SafeAlias(extension);
        if (safeName.Length <= 8 && safeExtension.Length <= 3 && safeName == name.ToUpperInvariant() && safeExtension == extension.ToUpperInvariant()) {
            byte[] direct = Encoding.ASCII.GetBytes(safeName.PadRight(8) + safeExtension.PadRight(3));
            if (!existing.Contains(Convert.ToHexString(direct))) { return direct; }
            }
        for (int suffix = 1; suffix <= MaximumEntries; suffix++) {
            string tail = "~" + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string prefix = safeName.Length == 0 ? "FILE" : safeName;
            string alias = prefix[..Math.Min(prefix.Length, 8 - tail.Length)] + tail;
            byte[] candidate = Encoding.ASCII.GetBytes(alias.PadRight(8) + safeExtension[..Math.Min(3, safeExtension.Length)].PadRight(3));
            if (!existing.Contains(Convert.ToHexString(candidate))) { return candidate; }
            }
        throw new IOException("No available FAT short-name alias.");
        }

    private static string SafeAlias(string name) {
        StringBuilder result = new StringBuilder();
        foreach (char value in name.ToUpperInvariant()) {
            if (value == ' ' || value == '.') { continue; }
            result.Append(char.IsAsciiLetterOrDigit(value) || "$%'-_@~`!(){}^#&".Contains(value) ? value : '_');
            }
        return result.ToString();
        }

    private static List<byte[]> LongNameRecords(string name, byte[] alias) {
        int count = (name.Length + 12) / 13;
        byte checksum = NameChecksum(alias);
        List<byte[]> result = new List<byte[]>(count);
        for (int ordinal = count; ordinal > 0; ordinal--) {
            byte[] record = new byte[32];
            record[0] = (byte)(ordinal | (ordinal == count ? 0x40 : 0));
            record[11] = 0x0f;
            record[13] = checksum;
            for (int position = 0; position < 13; position++) {
                int index = (ordinal - 1) * 13 + position;
                ushort value = index < name.Length ? name[index] : index == name.Length ? (ushort)0 : ushort.MaxValue;
                Put16(record, LongCharacterOffsets[position], value);
                }
            result.Add(record);
            }
        return result;
        }

    private static string Parent(string path) {
        int slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
        }
    }
