// SPDX-License-Identifier: GPL-3.0-or-later
using System.Reflection.PortableExecutable;
using CheatL.Core;

namespace CheatL.GodotProbe;

// An image marker can nominate an ABI. The live registry must still prove it.
internal sealed record Lua546ImageLayout(IReadOnlyList<MemoryRegion> RootSlots,
    IReadOnlyList<MemoryRegion> NativeVtables, IReadOnlyList<MemoryRegion> NativeCodeSpans)
{
    const int MaximumImageSections = 96;
    const int MaximumRootBytes = 2 * 1024 * 1024;

    internal static Lua546ImageLayout? ReadCandidate(ModuleInfo module)
    {
        if (!BoundedReader.Pointer(module.Address) || module.Length <= 0 || !Path.IsPathFullyQualified(module.Path))
            return null;
        try
        {
            using var file = File.OpenRead(module.Path);
            using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
            var headers = pe.PEHeaders;
            if (headers.CoffHeader.Machine != Machine.Amd64 || headers.PEHeader is not { Magic: PEMagic.PE32Plus } header
                || header.SizeOfImage != module.Length || headers.SectionHeaders.Length is < 1 or > MaximumImageSections)
                return null;
            var roots = new List<MemoryRegion>();
            var readOnly = new List<MemoryRegion>();
            var code = new List<MemoryRegion>();
            int rootBytes = 0;
            foreach (var section in headers.SectionHeaders)
            {
                var access = section.SectionCharacteristics;
                if (!access.HasFlag(SectionCharacteristics.MemRead)
                    || section.VirtualAddress <= 0 || section.VirtualSize <= 0
                    || (long)section.VirtualAddress + section.VirtualSize > module.Length)
                    continue;
                ulong address = module.Address + (uint)section.VirtualAddress;
                int prefix = (int)((sizeof(ulong) - (address & (sizeof(ulong) - 1))) & (sizeof(ulong) - 1));
                int alignedLength = Math.Max(0, section.VirtualSize - prefix) & ~(sizeof(ulong) - 1);
                if (alignedLength == 0) continue;
                var range = new MemoryRegion(address + (uint)prefix, alignedLength);
                if (access.HasFlag(SectionCharacteristics.MemExecute))
                {
                    code.Add(range);
                    continue;
                }
                if (access.HasFlag(SectionCharacteristics.MemWrite))
                {
                    if (range.Length > MaximumRootBytes - rootBytes) return null;
                    rootBytes += range.Length;
                    roots.Add(range);
                    continue;
                }

                readOnly.Add(range);
            }
            return roots.Count > 0 && code.Count > 0 && EmbeddedLua546Evidence.MatchesImage(file, headers)
                ? new(roots, readOnly, code) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }

}
