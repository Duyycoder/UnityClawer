using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace UnityClawer.Core.Il2Cpp;

public sealed record ElfSection(string Name, ulong VirtualAddress, ulong FileOffset, ulong Size, uint Type);

/// <summary>
/// Minimal read-only ELF reader for <c>libil2cpp.so</c>.
/// </summary>
/// <remarks>
/// Cpp2IL emits absolute data addresses for loads it could not lift, and on
/// Android those addresses point at GOT slots rather than at the data itself.
/// The final target only exists in the dynamic relocation table, so recovering
/// what a load actually reads requires applying <c>R_*_RELATIVE</c> relocations
/// the way the loader would. Only the parts needed for that are parsed here;
/// this is not a general ELF library.
/// </remarks>
public sealed class ElfImage : IDisposable
{
    private const uint ShtRel = 9;
    private const uint ShtRela = 4;
    private const uint ShtDynsym = 11;

    private const uint RArmRelative = 23;
    private const uint RAarch64Relative = 1027;

    private readonly SafeFileHandle handle;
    private readonly ElfSection[] sections;

    private ElfImage(SafeFileHandle handle, bool is64Bit, ElfSection[] sections)
    {
        this.handle = handle;
        Is64Bit = is64Bit;
        this.sections = sections;
    }

    public bool Is64Bit { get; }

    public IReadOnlyList<ElfSection> Sections => sections;

    /// <summary>Maps the address of a relocated slot to the address it resolves to.</summary>
    public Dictionary<ulong, ulong> RelativeRelocations { get; } = [];

    /// <summary>Maps a symbol address to its exported name, for the few symbols that survive stripping.</summary>
    public Dictionary<ulong, string> DynamicSymbols { get; } = [];

    public static ElfImage Load(string path)
    {
        SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            byte[] identity = Read(handle, 0, 64);
            if (identity[0] != 0x7F || identity[1] != 'E' || identity[2] != 'L' || identity[3] != 'F')
            {
                throw new InvalidDataException($"Not an ELF image: {path}");
            }

            bool is64Bit = identity[4] == 2;
            if (identity[5] != 1)
            {
                throw new InvalidDataException($"Only little-endian ELF images are supported: {path}");
            }

            ulong sectionHeaderOffset;
            ushort sectionHeaderSize;
            ushort sectionCount;
            ushort stringTableIndex;
            if (is64Bit)
            {
                sectionHeaderOffset = BinaryPrimitives.ReadUInt64LittleEndian(identity.AsSpan(0x28));
                sectionHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(identity.AsSpan(0x3A));
                sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(identity.AsSpan(0x3C));
                stringTableIndex = BinaryPrimitives.ReadUInt16LittleEndian(identity.AsSpan(0x3E));
            }
            else
            {
                sectionHeaderOffset = BinaryPrimitives.ReadUInt32LittleEndian(identity.AsSpan(0x20));
                sectionHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(identity.AsSpan(0x2E));
                sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(identity.AsSpan(0x30));
                stringTableIndex = BinaryPrimitives.ReadUInt16LittleEndian(identity.AsSpan(0x32));
            }

            if (sectionCount == 0 || sectionHeaderOffset == 0)
            {
                throw new InvalidDataException($"ELF image has no section headers: {path}");
            }

            byte[] headers = Read(handle, (long)sectionHeaderOffset, sectionHeaderSize * sectionCount);
            (uint NameOffset, uint Type, ulong Address, ulong Offset, ulong Size, uint Link)[] raw =
                new (uint, uint, ulong, ulong, ulong, uint)[sectionCount];
            for (int index = 0; index < sectionCount; index++)
            {
                int start = index * sectionHeaderSize;
                raw[index] = is64Bit
                    ? (BinaryPrimitives.ReadUInt32LittleEndian(headers.AsSpan(start)),
                       BinaryPrimitives.ReadUInt32LittleEndian(headers.AsSpan(start + 0x04)),
                       BinaryPrimitives.ReadUInt64LittleEndian(headers.AsSpan(start + 0x10)),
                       BinaryPrimitives.ReadUInt64LittleEndian(headers.AsSpan(start + 0x18)),
                       BinaryPrimitives.ReadUInt64LittleEndian(headers.AsSpan(start + 0x20)),
                       BinaryPrimitives.ReadUInt32LittleEndian(headers.AsSpan(start + 0x28)))
                    : (BinaryPrimitives.ReadUInt32LittleEndian(headers.AsSpan(start)),
                       BinaryPrimitives.ReadUInt32LittleEndian(headers.AsSpan(start + 0x04)),
                       BinaryPrimitives.ReadUInt32LittleEndian(headers.AsSpan(start + 0x0C)),
                       BinaryPrimitives.ReadUInt32LittleEndian(headers.AsSpan(start + 0x10)),
                       BinaryPrimitives.ReadUInt32LittleEndian(headers.AsSpan(start + 0x14)),
                       BinaryPrimitives.ReadUInt32LittleEndian(headers.AsSpan(start + 0x18)));
            }

            byte[] sectionNames = Read(handle, (long)raw[stringTableIndex].Offset, (int)raw[stringTableIndex].Size);
            ElfSection[] sections = new ElfSection[sectionCount];
            for (int index = 0; index < sectionCount; index++)
            {
                sections[index] = new ElfSection(
                    ReadCString(sectionNames, raw[index].NameOffset),
                    raw[index].Address,
                    raw[index].Offset,
                    raw[index].Size,
                    raw[index].Type);
            }

            ElfImage image = new(handle, is64Bit, sections);
            image.LoadRelocations(raw);
            image.LoadDynamicSymbols(raw);
            return image;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Resolves a relocated slot address to the address stored in it after loading.</summary>
    public bool TryResolveSlot(ulong slotAddress, out ulong target) =>
        RelativeRelocations.TryGetValue(slotAddress, out target);

    public ElfSection? FindSectionForAddress(ulong virtualAddress)
    {
        foreach (ElfSection section in sections)
        {
            if (section.VirtualAddress != 0 && virtualAddress >= section.VirtualAddress
                && virtualAddress < section.VirtualAddress + section.Size)
            {
                return section;
            }
        }

        return null;
    }

    private void LoadRelocations((uint NameOffset, uint Type, ulong Address, ulong Offset, ulong Size, uint Link)[] raw)
    {
        foreach ((uint _, uint type, ulong _, ulong offset, ulong size, uint _) in raw)
        {
            if (type is not (ShtRel or ShtRela) || size == 0)
            {
                continue;
            }

            bool hasAddend = type == ShtRela;
            int entrySize = Is64Bit ? (hasAddend ? 24 : 16) : (hasAddend ? 12 : 8);
            byte[] table = Read(handle, (long)offset, (int)size);
            for (int cursor = 0; cursor + entrySize <= table.Length; cursor += entrySize)
            {
                ulong slot;
                uint relocationType;
                long addend;
                if (Is64Bit)
                {
                    slot = BinaryPrimitives.ReadUInt64LittleEndian(table.AsSpan(cursor));
                    relocationType = (uint)BinaryPrimitives.ReadUInt64LittleEndian(table.AsSpan(cursor + 8));
                    addend = hasAddend ? BinaryPrimitives.ReadInt64LittleEndian(table.AsSpan(cursor + 16)) : 0;
                }
                else
                {
                    slot = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(cursor));
                    relocationType = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(cursor + 4)) & 0xFF;
                    addend = hasAddend ? BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(cursor + 8)) : 0;
                }

                if (relocationType != (Is64Bit ? RAarch64Relative : RArmRelative))
                {
                    continue;
                }

                // REL sections keep the addend in the slot itself, the way the loader reads it.
                if (!hasAddend)
                {
                    long? slotOffset = AddressToFileOffset(slot);
                    if (slotOffset is null)
                    {
                        continue;
                    }

                    byte[] inline = Read(handle, slotOffset.Value, Is64Bit ? 8 : 4);
                    addend = Is64Bit
                        ? BinaryPrimitives.ReadInt64LittleEndian(inline)
                        : BinaryPrimitives.ReadInt32LittleEndian(inline);
                }

                if (addend > 0)
                {
                    RelativeRelocations[slot] = (ulong)addend;
                }
            }
        }
    }

    private void LoadDynamicSymbols((uint NameOffset, uint Type, ulong Address, ulong Offset, ulong Size, uint Link)[] raw)
    {
        for (int index = 0; index < raw.Length; index++)
        {
            if (raw[index].Type != ShtDynsym || raw[index].Size == 0)
            {
                continue;
            }

            uint stringTableIndex = raw[index].Link;
            if (stringTableIndex >= raw.Length)
            {
                continue;
            }

            byte[] strings = Read(handle, (long)raw[stringTableIndex].Offset, (int)raw[stringTableIndex].Size);
            byte[] table = Read(handle, (long)raw[index].Offset, (int)raw[index].Size);
            int entrySize = Is64Bit ? 24 : 16;
            for (int cursor = 0; cursor + entrySize <= table.Length; cursor += entrySize)
            {
                uint nameOffset = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(cursor));
                ulong value = Is64Bit
                    ? BinaryPrimitives.ReadUInt64LittleEndian(table.AsSpan(cursor + 8))
                    : BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(cursor + 4));
                if (nameOffset == 0 || value == 0)
                {
                    continue;
                }

                string name = ReadCString(strings, nameOffset);
                if (name.Length > 0)
                {
                    DynamicSymbols[value] = name;
                }
            }
        }
    }

    private long? AddressToFileOffset(ulong virtualAddress)
    {
        ElfSection? section = FindSectionForAddress(virtualAddress);
        return section is null ? null : (long)(section.FileOffset + (virtualAddress - section.VirtualAddress));
    }

    private static byte[] Read(SafeFileHandle handle, long offset, int length)
    {
        byte[] buffer = new byte[length];
        int read = 0;
        while (read < length)
        {
            int chunk = RandomAccess.Read(handle, buffer.AsSpan(read), offset + read);
            if (chunk == 0)
            {
                throw new EndOfStreamException($"Unexpected end of ELF image at offset {offset + read}.");
            }

            read += chunk;
        }

        return buffer;
    }

    private static string ReadCString(byte[] buffer, uint offset)
    {
        if (offset >= buffer.Length)
        {
            return string.Empty;
        }

        int end = (int)offset;
        while (end < buffer.Length && buffer[end] != 0)
        {
            end++;
        }

        return System.Text.Encoding.UTF8.GetString(buffer, (int)offset, end - (int)offset);
    }

    public void Dispose() => handle.Dispose();
}
