using System.Text;

namespace ChargePilot.Lenovo.PowerBattery;

internal sealed record PortableExecutableImage(
    string Architecture,
    IReadOnlySet<string> Exports,
    IReadOnlyList<string> Imports);

internal static class PortableExecutableImageReader
{
    public static PortableExecutableImage Read(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        return Read(bytes);
    }

    internal static PortableExecutableImage Read(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        RequireRange(bytes, 0, 64, "DOS header");

        int peOffset = checked((int)ReadUInt32(bytes, 0x3C));
        RequireRange(bytes, peOffset, 24, "PE header");
        if (ReadUInt32(bytes, peOffset) != 0x00004550)
        {
            throw new InvalidDataException("The file does not contain a PE header.");
        }

        ushort machine = ReadUInt16(bytes, peOffset + 4);
        ushort sectionCount = ReadUInt16(bytes, peOffset + 6);
        ushort optionalHeaderSize = ReadUInt16(bytes, peOffset + 20);
        int optionalHeaderOffset = peOffset + 24;
        RequireRange(bytes, optionalHeaderOffset, optionalHeaderSize, "optional header");

        ushort magic = ReadUInt16(bytes, optionalHeaderOffset);
        int directoryOffset = magic switch
        {
            0x10B => optionalHeaderOffset + 96,
            0x20B => optionalHeaderOffset + 112,
            _ => throw new InvalidDataException($"Unsupported optional-header magic 0x{magic:X4}."),
        };

        RequireRange(bytes, directoryOffset, 16, "data directories");
        int sectionOffset = optionalHeaderOffset + optionalHeaderSize;
        List<Section> sections = ReadSections(bytes, sectionOffset, sectionCount);

        uint exportDirectoryRva = ReadUInt32(bytes, directoryOffset);
        uint importDirectoryRva = ReadUInt32(bytes, directoryOffset + 8);

        return new PortableExecutableImage(
            ArchitectureFromMachine(machine),
            ReadExports(bytes, exportDirectoryRva, sections),
            ReadImports(bytes, importDirectoryRva, sections));
    }

    private static List<Section> ReadSections(byte[] bytes, int offset, ushort count)
    {
        const int SectionSize = 40;
        RequireRange(bytes, offset, checked(count * SectionSize), "section table");

        var sections = new List<Section>(count);
        for (int index = 0; index < count; index++)
        {
            int sectionOffset = offset + (index * SectionSize);
            uint virtualSize = ReadUInt32(bytes, sectionOffset + 8);
            uint virtualAddress = ReadUInt32(bytes, sectionOffset + 12);
            uint rawSize = ReadUInt32(bytes, sectionOffset + 16);
            uint rawOffset = ReadUInt32(bytes, sectionOffset + 20);
            sections.Add(new Section(virtualAddress, virtualSize, rawSize, rawOffset));
        }

        return sections;
    }

    private static IReadOnlySet<string> ReadExports(byte[] bytes, uint exportDirectoryRva, IReadOnlyList<Section> sections)
    {
        if (exportDirectoryRva == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        int directoryOffset = RvaToOffset(exportDirectoryRva, sections, bytes.Length);
        RequireRange(bytes, directoryOffset, 40, "export directory");
        uint nameCount = ReadUInt32(bytes, directoryOffset + 24);
        if (nameCount == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        uint namePointerRva = ReadUInt32(bytes, directoryOffset + 32);
        int namePointerOffset = RvaToOffset(namePointerRva, sections, bytes.Length);
        RequireRange(bytes, namePointerOffset, checked((int)nameCount * 4), "export name pointers");

        var exports = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < nameCount; index++)
        {
            uint nameRva = ReadUInt32(bytes, namePointerOffset + (index * 4));
            exports.Add(ReadAsciiZ(bytes, RvaToOffset(nameRva, sections, bytes.Length)));
        }

        return exports;
    }

    private static IReadOnlyList<string> ReadImports(byte[] bytes, uint importDirectoryRva, IReadOnlyList<Section> sections)
    {
        if (importDirectoryRva == 0)
        {
            return Array.Empty<string>();
        }

        const int DescriptorSize = 20;
        var imports = new List<string>();
        int descriptorOffset = RvaToOffset(importDirectoryRva, sections, bytes.Length);
        while (true)
        {
            RequireRange(bytes, descriptorOffset, DescriptorSize, "import descriptor");
            uint originalFirstThunk = ReadUInt32(bytes, descriptorOffset);
            uint nameRva = ReadUInt32(bytes, descriptorOffset + 12);
            uint firstThunk = ReadUInt32(bytes, descriptorOffset + 16);
            if (originalFirstThunk == 0 && nameRva == 0 && firstThunk == 0)
            {
                break;
            }

            imports.Add(ReadAsciiZ(bytes, RvaToOffset(nameRva, sections, bytes.Length)));
            descriptorOffset += DescriptorSize;
        }

        return imports;
    }

    internal static int RvaToOffset(uint rva, IReadOnlyList<Section> sections, int fileLength)
    {
        foreach (Section section in sections)
        {
            ulong mappedSize = Math.Max((ulong)section.VirtualSize, section.RawSize);
            ulong sectionEnd = (ulong)section.VirtualAddress + mappedSize;
            if (rva < section.VirtualAddress || rva >= sectionEnd)
            {
                continue;
            }

            ulong delta = rva - section.VirtualAddress;
            if (delta >= section.RawSize)
            {
                throw new InvalidDataException($"RVA 0x{rva:X8} falls in uninitialized section tail past raw data.");
            }

            ulong offset = (ulong)section.RawOffset + delta;
            if (offset < (ulong)fileLength)
            {
                return checked((int)offset);
            }
        }

        throw new InvalidDataException($"RVA 0x{rva:X8} does not map to file data.");
    }

    private static string ReadAsciiZ(byte[] bytes, int offset)
    {
        RequireRange(bytes, offset, 1, "ASCII string");
        int end = offset;
        while (end < bytes.Length && bytes[end] != 0)
        {
            end++;
        }

        if (end == bytes.Length)
        {
            throw new InvalidDataException("Unterminated PE string.");
        }

        return Encoding.ASCII.GetString(bytes, offset, end - offset);
    }

    private static string ArchitectureFromMachine(ushort machine) => machine switch
    {
        0x8664 => "x64",
        0x014C => "x86",
        0xAA64 => "ARM64",
        _ => $"Unknown (0x{machine:X4})",
    };

    private static ushort ReadUInt16(byte[] bytes, int offset)
    {
        RequireRange(bytes, offset, 2, "UInt16");
        return BitConverter.ToUInt16(bytes, offset);
    }

    private static uint ReadUInt32(byte[] bytes, int offset)
    {
        RequireRange(bytes, offset, 4, "UInt32");
        return BitConverter.ToUInt32(bytes, offset);
    }

    private static void RequireRange(byte[] bytes, int offset, int count, string context)
    {
        if (offset < 0 || count < 0 || offset > bytes.Length - count)
        {
            throw new InvalidDataException($"Invalid {context} range.");
        }
    }

    internal sealed record Section(uint VirtualAddress, uint VirtualSize, uint RawSize, uint RawOffset);
}
