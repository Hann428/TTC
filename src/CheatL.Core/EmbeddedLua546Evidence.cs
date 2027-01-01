using System.Reflection.PortableExecutable;

namespace CheatL.Core;

// The marker nominates a supported ABI. Only live structure checks can confirm a Lua state.
public static class EmbeddedLua546Evidence
{
    public const string EnginePrefix = "Lua 5.4.6";
    const int MaximumImageSections = 96;
    const int MarkerReadBudget = 4 * 1024 * 1024;

    public static bool MatchesExecutable(string executablePath)
    {
        try
        {
            using var file = File.OpenRead(executablePath);
            using var reader = new PEReader(file, PEStreamOptions.LeaveOpen);
            return MatchesImage(file, reader.PEHeaders);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
        {
            return false;
        }
    }

    public static bool MatchesImage(Stream file, PEHeaders headers)
    {
        if (headers.CoffHeader.Machine != Machine.Amd64
            || (headers.CoffHeader.Characteristics & Characteristics.ExecutableImage) == 0
            || headers.IsDll || headers.CorHeader != null
            || headers.PEHeader is not { Magic: PEMagic.PE32Plus, SizeOfHeaders: > 0 } image
            || headers.SectionHeaders.Length is < 1 or > MaximumImageSections)
            return false;

        var mapped = headers.SectionHeaders.Where(section => MappedReadSection(section, image)).ToArray();
        const SectionCharacteristics execute = SectionCharacteristics.MemExecute;
        const SectionCharacteristics write = SectionCharacteristics.MemWrite;
        if (!mapped.Any(section => (section.SectionCharacteristics & execute) != 0)
            || !mapped.Any(section => (section.SectionCharacteristics & (write | execute)) == write))
            return false;

        int remaining = MarkerReadBudget;
        foreach (var section in mapped)
        {
            const SectionCharacteristics initialized = SectionCharacteristics.ContainsInitializedData;
            if ((section.SectionCharacteristics & (initialized | write | execute | SectionCharacteristics.ContainsCode)) != initialized)
                continue;
            int count = Math.Min(section.SizeOfRawData, section.VirtualSize);
            long start = section.PointerToRawData, end = start + section.SizeOfRawData;
            long endRva = (long)section.VirtualAddress + section.VirtualSize;
            if (count <= 0 || count > remaining || start < image.SizeOfHeaders || end > file.Length
                || headers.SectionHeaders.Count(other => other.SizeOfRawData > 0 && other.PointerToRawData < end
                    && (long)other.PointerToRawData + other.SizeOfRawData > start) != 1
                || headers.SectionHeaders.Count(other => other.VirtualSize > 0 && other.VirtualAddress < endRva
                    && (long)other.VirtualAddress + other.VirtualSize > section.VirtualAddress) != 1)
                continue;
            var bytes = new byte[count];
            file.Position = start;
            file.ReadExactly(bytes);
            remaining -= count;
            if (ContainsRelease(bytes)) return true;
        }
        return false;
    }

    static bool MappedReadSection(SectionHeader section, PEHeader image) =>
        (section.SectionCharacteristics & SectionCharacteristics.MemRead) != 0
        && section.VirtualAddress >= image.SizeOfHeaders && section.VirtualSize > 0
        && (long)section.VirtualAddress + section.VirtualSize <= image.SizeOfImage;

    public static bool ContainsRelease(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> marker = "Lua 5.4.6"u8;
        for (int offset = 0; offset < data.Length;)
        {
            int index = data[offset..].IndexOf(marker);
            if (index < 0) return false;
            int start = offset + index;
            offset = start + marker.Length;
            if ((start == 0 || IsBoundary(data[start - 1]))
                && offset < data.Length && IsBoundary(data[offset]))
                return true;
        }
        return false;
    }

    static bool IsBoundary(byte value) => value is 0 or (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';
}
