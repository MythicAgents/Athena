using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Invoker.Dynamic;

namespace Agent
{
    internal sealed class Coff : IDisposable
    {
        private const int DefaultGlobalBufferSize = 1024;
        private const string InternalDllName = "RunOF";
        private const string EntryWrapperSymbol = "go_wrapper";
        private const string BeaconWakeupSymbol = "BeaconWakeup";
        private const string BeaconGetStopJobEventSymbol = "BeaconGetStopJobEvent";
        private const uint ImageScnCntUninitializedData = 0x00000080;

        private readonly IAT iat;
        private readonly Arch myArch;
        private readonly List<IMAGE_SECTION_HEADER> sectionHeaders = new();
        private readonly List<IMAGE_SYMBOL> symbols = new();
        private readonly List<SectionAllocation> allocations = new();

        private IMAGE_FILE_HEADER fileHeader;
        private string[] symbolNames = Array.Empty<string>();
        private Arch bofArch;
        private string importPrefix = string.Empty;
        private string helperPrefix = string.Empty;
        private string entrySymbol = "go";
        private bool disposed;

        internal IntPtr base_addr;
        internal int size;

        public IntPtr global_buffer { get; private set; }
        public IntPtr global_buffer_size_ptr { get; private set; }
        public int global_buffer_size { get; set; } = DefaultGlobalBufferSize;
        public IntPtr argument_buffer { get; private set; }
        public int argument_buffer_size { get; set; }
        public bool UsesAsyncApis { get; private set; }

        private delegate IntPtr VaDelegate(IntPtr lpStartAddr, uint size, uint flAllocationType, uint flProtect);
        private delegate bool VpDelegate(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);
        private delegate nint GphDelegate();
        private delegate IntPtr HaDelegate(IntPtr hHeap, uint dwFlags, uint dwBytes);
        private delegate bool HfDelegate(IntPtr hHeap, uint dwFlags, IntPtr lpMem);
        private delegate bool VfDelegate(IntPtr pAddress, uint size, uint freeType);

        private enum Arch
        {
            I386 = 0,
            Amd64 = 1
        }

        private readonly record struct SectionAllocation(IntPtr Address, uint Characteristics, int Size, string Name);

        private Coff(IAT? iat)
        {
            this.iat = iat ?? new IAT();
            this.myArch = Environment.Is64BitProcess ? Arch.Amd64 : Arch.I386;
        }

        public static bool TryLoad(byte[] fileContents, IAT? iat, [NotNullWhen(true)] out Coff? coff, out string error)
        {
            ArgumentNullException.ThrowIfNull(fileContents);

            var instance = new Coff(iat);
            if (!instance.Load(fileContents, out error))
            {
                instance.Dispose();
                coff = null;
                return false;
            }

            coff = instance;
            return true;
        }

        private bool Load(byte[] fileContents, out string error)
        {
            error = string.Empty;
            try
            {
                if (!this.iat.IsInitialized)
                {
                    error = this.iat.LastError ?? "IAT is not initialized.";
                    return false;
                }

                this.fileHeader = Deserialize<IMAGE_FILE_HEADER>(fileContents);

                if (!TryResolveArchitecture(out error))
                {
                    return false;
                }

                ConfigureArchPrefixes();

                if (this.fileHeader.SizeOfOptionalHeader != 0)
                {
                    error = "Object file had an optional header, not standards-conforming.";
                    return false;
                }

                using var stream = new MemoryStream(fileContents, writable: false);
                using var reader = new BinaryReader(stream);

                if (!TryReadSections(stream, reader, out error) ||
                    !TryReadSymbols(stream, reader, out error) ||
                    !TryMapSections(fileContents, out error))
                {
                    return false;
                }

                foreach (IMAGE_SECTION_HEADER sectionHeader in this.sectionHeaders)
                {
                    if (!ResolveRelocs(stream, reader, sectionHeader, out error))
                    {
                        return false;
                    }
                }

                return true;
            }
            catch (Exception e)
            {
                error = $"Unable to load object file: {e.Message}";
                return false;
            }
        }

        private bool TryResolveArchitecture(out string error)
        {
            error = string.Empty;
            switch (this.fileHeader.Machine)
            {
                case IMAGE_FILE_MACHINE.IMAGE_FILE_MACHINE_AMD64:
                    this.bofArch = Arch.Amd64;
                    break;
                case IMAGE_FILE_MACHINE.IMAGE_FILE_MACHINE_I386:
                    this.bofArch = Arch.I386;
                    break;
                default:
                    error = $"Unsupported COFF machine architecture: 0x{(ushort)this.fileHeader.Machine:X4}";
                    return false;
            }

            if (this.bofArch != this.myArch)
            {
                error = $"Object file architecture {this.bofArch} does not match process architecture {this.myArch}";
                return false;
            }

            return true;
        }

        private void ConfigureArchPrefixes()
        {
            if (this.bofArch == Arch.I386)
            {
                this.importPrefix = "__imp__";
                this.helperPrefix = "_";
                this.entrySymbol = "_go";
                return;
            }

            this.importPrefix = "__imp_";
            this.helperPrefix = string.Empty;
            this.entrySymbol = "go";
        }

        private bool TryReadSections(MemoryStream stream, BinaryReader reader, out string error)
        {
            error = string.Empty;
            int headerSize = Marshal.SizeOf<IMAGE_FILE_HEADER>();
            int sectionSize = Marshal.SizeOf<IMAGE_SECTION_HEADER>();
            long requiredEnd = headerSize + (long)this.fileHeader.NumberOfSections * sectionSize;

            if (requiredEnd > stream.Length)
            {
                error = "Truncated COFF file: section headers extend past end of file.";
                return false;
            }

            stream.Seek(headerSize, SeekOrigin.Begin);
            for (int i = 0; i < this.fileHeader.NumberOfSections; i++)
            {
                this.sectionHeaders.Add(Deserialize<IMAGE_SECTION_HEADER>(reader.ReadBytes(sectionSize)));
            }

            return true;
        }

        private bool TryReadSymbols(MemoryStream stream, BinaryReader reader, out string error)
        {
            error = string.Empty;
            int symbolSize = Marshal.SizeOf<IMAGE_SYMBOL>();
            long symbolTableEnd = (long)this.fileHeader.PointerToSymbolTable + (long)this.fileHeader.NumberOfSymbols * symbolSize;

            if (symbolTableEnd > stream.Length)
            {
                error = "Truncated COFF file: symbol table extends past end of file.";
                return false;
            }

            stream.Seek(this.fileHeader.PointerToSymbolTable, SeekOrigin.Begin);
            for (uint i = 0; i < this.fileHeader.NumberOfSymbols; i++)
            {
                this.symbols.Add(Deserialize<IMAGE_SYMBOL>(reader.ReadBytes(symbolSize)));
            }

            this.symbolNames = new string[this.symbols.Count];
            for (int i = 0; i < this.symbols.Count; i++)
            {
                if (!TryReadSymbolName(stream, reader, symbolTableEnd, this.symbols[i], out string name, out error))
                {
                    return false;
                }

                this.symbolNames[i] = name;
                i += this.symbols[i].NumberofAuxSymbols;
            }

            return true;
        }

        private static bool TryReadSymbolName(
            MemoryStream stream,
            BinaryReader reader,
            long stringTableOffset,
            IMAGE_SYMBOL symbol,
            out string name,
            out string error)
        {
            error = string.Empty;
            if (symbol.Name[0] != 0 || symbol.Name[1] != 0 || symbol.Name[2] != 0 || symbol.Name[3] != 0)
            {
                name = Encoding.ASCII.GetString(symbol.Name).TrimEnd('\0');
                return true;
            }

            uint offset = BitConverter.ToUInt32(symbol.Name, 4);
            long targetOffset = stringTableOffset + offset;
            if (targetOffset < 0 || targetOffset >= stream.Length)
            {
                name = string.Empty;
                error = $"Symbol string table offset 0x{offset:X} is out of bounds.";
                return false;
            }

            long savedPos = stream.Position;
            stream.Seek(targetOffset, SeekOrigin.Begin);

            var characters = new List<byte>();
            while (stream.Position < stream.Length)
            {
                byte c = reader.ReadByte();
                if (c == 0)
                {
                    break;
                }
                characters.Add(c);
            }

            stream.Seek(savedPos, SeekOrigin.Begin);
            name = Encoding.ASCII.GetString(characters.ToArray());
            return true;
        }

        private bool TryMapSections(byte[] fileContents, out string error)
        {
            error = string.Empty;
            int pageSize = Environment.SystemPageSize;
            long totalPages = 0;

            foreach (IMAGE_SECTION_HEADER sectionHeader in this.sectionHeaders)
            {
                uint mappedSize = GetSectionMappedSize(sectionHeader);
                if (mappedSize > 0)
                {
                    totalPages += PagesForBytes(mappedSize, pageSize);
                }
            }

            if (totalPages == 0)
            {
                return true;
            }

            long totalBytes = totalPages * pageSize;
            if (totalBytes > int.MaxValue)
            {
                error = "Object file mapped size exceeds supported limit.";
                return false;
            }

            this.size = (int)totalBytes;

            this.base_addr = ReserveMemoryNear(this.iat.BaseAddress, (uint)this.size);
            if (this.base_addr == IntPtr.Zero)
            {
                error = "Failed to reserve memory for object file.";
                return false;
            }

            int committedPages = 0;
            for (int i = 0; i < this.sectionHeaders.Count; i++)
            {
                IMAGE_SECTION_HEADER sectionHeader = this.sectionHeaders[i];
                uint mappedSize = GetSectionMappedSize(sectionHeader);
                if (mappedSize == 0)
                {
                    continue;
                }

                int sectionPages = PagesForBytes(mappedSize, pageSize);
                int sectionAllocSize = sectionPages * pageSize;
                IntPtr sectionTarget = IntPtr.Add(this.base_addr, committedPages * pageSize);

                object[] commitParams = { sectionTarget, (uint)sectionAllocSize, NativeDeclarations.MEM_COMMIT, NativeDeclarations.PAGE_EXECUTE_READWRITE };
                IntPtr addr = Generic.InvokeFunc<nint>(Resolver.GetFunc("va"), typeof(VaDelegate), ref commitParams);
                if (addr == IntPtr.Zero)
                {
                    error = "Failed to commit memory for section.";
                    return false;
                }

                committedPages += sectionPages;

                bool hasRawData = sectionHeader.PointerToRawData != 0 &&
                                  sectionHeader.SizeOfRawData != 0 &&
                                  (sectionHeader.Characteristics & ImageScnCntUninitializedData) == 0;

                if (hasRawData)
                {
                    long rawEnd = (long)sectionHeader.PointerToRawData + sectionHeader.SizeOfRawData;
                    if (rawEnd > fileContents.Length)
                    {
                        error = $"Section {Encoding.ASCII.GetString(sectionHeader.Name).TrimEnd('\0')} raw data extends past end of file.";
                        return false;
                    }

                    Marshal.Copy(fileContents, (int)sectionHeader.PointerToRawData, addr, (int)sectionHeader.SizeOfRawData);
                }

                sectionHeader.PointerToRawData = (uint)(addr.ToInt64() - this.base_addr.ToInt64());
                this.sectionHeaders[i] = sectionHeader;

                string sectionName = Encoding.ASCII.GetString(sectionHeader.Name).TrimEnd('\0');
                this.allocations.Add(new SectionAllocation(addr, sectionHeader.Characteristics, sectionAllocSize, sectionName));
            }

            return true;
        }

        private static IntPtr ReserveMemoryNear(IntPtr anchor, uint allocSize)
        {
            const long AllocationGranularity = 0x10000;
            const long MinValidAddress = 0x10000;
            const long MaxProbeDistance = 0x70000000; // stay well inside ±2GB for REL32

            IntPtr vaFunc = Resolver.GetFunc("va");

            if (anchor != IntPtr.Zero)
            {
                long alignedAnchor = anchor.ToInt64() & ~(AllocationGranularity - 1);
                long step = ((long)allocSize + AllocationGranularity - 1) & ~(AllocationGranularity - 1);

                for (long offset = step; offset <= MaxProbeDistance; offset += step)
                {
                    long highCandidate = alignedAnchor + offset;
                    IntPtr reserved = TryReserveAt(vaFunc, new IntPtr(highCandidate), allocSize);
                    if (reserved != IntPtr.Zero)
                    {
                        return reserved;
                    }

                    long lowCandidate = alignedAnchor - offset;
                    if (lowCandidate >= MinValidAddress)
                    {
                        reserved = TryReserveAt(vaFunc, new IntPtr(lowCandidate), allocSize);
                        if (reserved != IntPtr.Zero)
                        {
                            return reserved;
                        }
                    }
                }
            }

            return TryReserveAt(vaFunc, IntPtr.Zero, allocSize);
        }

        private static IntPtr TryReserveAt(IntPtr vaFunc, IntPtr address, uint allocSize)
        {
            object[] reserveParams = { address, allocSize, NativeDeclarations.MEM_RESERVE, NativeDeclarations.PAGE_EXECUTE_READWRITE };
            return Generic.InvokeFunc<nint>(vaFunc, typeof(VaDelegate), ref reserveParams);
        }

        private static uint GetSectionMappedSize(IMAGE_SECTION_HEADER sectionHeader)
        {
            return sectionHeader.SizeOfRawData > 0
                ? sectionHeader.SizeOfRawData
                : sectionHeader.PhysicalAddressVirtualSize;
        }

        private static int PagesForBytes(uint byteSize, int pageSize)
        {
            return (int)(((ulong)byteSize + (ulong)pageSize - 1) / (ulong)pageSize);
        }

        public bool SetPermissions(out string error)
        {
            foreach (SectionAllocation alloc in this.allocations)
            {
                uint pagePermissions = MapSectionProtection(alloc.Characteristics);
                uint oldProtect = 0;
                object[] vpParams = { alloc.Address, (UIntPtr)alloc.Size, pagePermissions, oldProtect };
                bool ok = Generic.InvokeFunc<bool>(Resolver.GetFunc("vp"), typeof(VpDelegate), ref vpParams);
                if (!ok)
                {
                    error = $"VirtualProtect failed for section {alloc.Name} (0x{pagePermissions:X}).";
                    return false;
                }
            }

            error = string.Empty;
            return true;
        }

        private static uint MapSectionProtection(uint characteristics)
        {
            bool x = (characteristics & NativeDeclarations.IMAGE_SCN_MEM_EXECUTE) != 0;
            bool r = (characteristics & NativeDeclarations.IMAGE_SCN_MEM_READ) != 0;
            bool w = (characteristics & NativeDeclarations.IMAGE_SCN_MEM_WRITE) != 0;

            return (x, r, w) switch
            {
                (true, true, true) => NativeDeclarations.PAGE_EXECUTE_READWRITE,
                (true, true, false) => NativeDeclarations.PAGE_EXECUTE_READ,
                (true, false, false) => NativeDeclarations.PAGE_EXECUTE,
                (true, false, true) => NativeDeclarations.PAGE_EXECUTE_READWRITE,
                (false, true, true) => NativeDeclarations.PAGE_READWRITE,
                (false, true, false) => NativeDeclarations.PAGE_READONLY,
                (false, false, true) => NativeDeclarations.PAGE_READWRITE,
                (false, false, false) => NativeDeclarations.PAGE_NOACCESS,
            };
        }

        public bool TryResolveHelpers(byte[] serialised_args, bool debug, out IntPtr entry_addr, out string error)
        {
            bool globalBufferFound = false;
            bool globalBufferLenFound = false;
            bool argumentBufferFound = false;
            bool argumentBufferLengthFound = false;
            entry_addr = IntPtr.Zero;
            error = string.Empty;

            for (int i = 0; i < this.symbols.Count; i++)
            {
                IMAGE_SYMBOL symbol = this.symbols[i];
                string symbolName = this.symbolNames[i];
                i += symbol.NumberofAuxSymbols;

                if (string.IsNullOrEmpty(symbolName))
                {
                    continue;
                }

                if ((symbolName.StartsWith(this.helperPrefix + "Beacon", StringComparison.Ordinal) ||
                     symbolName.StartsWith(this.helperPrefix + "toWideChar", StringComparison.Ordinal)) &&
                    symbol.Type == IMAGE_SYMBOL_TYPE.IMAGE_SYM_TYPE_FUNC)
                {
                    if (!TryGetSymbolAddress(symbol, out IntPtr symbolAddr, out error))
                    {
                        return false;
                    }

                    string cleanName = StripPrefix(symbolName, this.helperPrefix);
                    if (this.iat.Add(InternalDllName, cleanName, symbolAddr) == IntPtr.Zero)
                    {
                        error = this.iat.LastError ?? $"Unable to add helper {symbolName} to IAT";
                        return false;
                    }
                }
                else if (symbolName == this.helperPrefix + "global_buffer")
                {
                    if (!TryInitGlobalBuffer(symbol, out error))
                    {
                        return false;
                    }

                    globalBufferFound = true;
                }
                else if (symbolName == this.helperPrefix + "argument_buffer")
                {
                    if (!TryInitArgumentBuffer(symbol, serialised_args, out error))
                    {
                        return false;
                    }

                    argumentBufferFound = true;
                }
                else if (symbolName == this.helperPrefix + "argument_buffer_length")
                {
                    if (!TryGetSymbolAddress(symbol, out IntPtr symbolAddr, out error))
                    {
                        return false;
                    }

                    this.argument_buffer_size = serialised_args.Length;
                    Marshal.WriteInt32(symbolAddr, this.argument_buffer_size);
                    argumentBufferLengthFound = true;
                }
                else if (symbolName == this.helperPrefix + "global_buffer_len")
                {
                    if (!TryGetSymbolAddress(symbol, out IntPtr symbolAddr, out error))
                    {
                        return false;
                    }

                    Marshal.WriteInt32(symbolAddr, this.global_buffer_size);
                    this.global_buffer_size_ptr = symbolAddr;
                    globalBufferLenFound = true;
                }
                else if (symbolName == this.helperPrefix + EntryWrapperSymbol)
                {
                    if (!TryGetSymbolAddress(symbol, out entry_addr, out error))
                    {
                        return false;
                    }
                }
                else if (symbolName == this.helperPrefix + "global_debug_flag")
                {
                    if (!TryGetSymbolAddress(symbol, out IntPtr symbolAddr, out error))
                    {
                        return false;
                    }

                    Marshal.WriteInt32(symbolAddr, debug ? 1 : 0);
                }
            }

            if (!globalBufferFound || !globalBufferLenFound || !argumentBufferFound || !argumentBufferLengthFound)
            {
                error = $"Unable to find a required symbol in your helper object: global_buffer: {globalBufferFound} \nglobal_buffer_len: {globalBufferLenFound} \nargument_buffer: {argumentBufferFound} \nargument_buffer_length: {argumentBufferLengthFound}";
                return false;
            }

            if (entry_addr == IntPtr.Zero)
            {
                error = $"Unable to find entry point {this.helperPrefix + EntryWrapperSymbol}";
                return false;
            }

            return true;
        }

        private bool TryInitGlobalBuffer(IMAGE_SYMBOL symbol, out string error)
        {
            if (!TryGetSymbolAddress(symbol, out IntPtr symbolAddr, out error))
            {
                return false;
            }

            object[] gphParams = Array.Empty<object>();
            nint heapHandle = Generic.InvokeFunc<nint>(Resolver.GetFunc("gph"), typeof(GphDelegate), ref gphParams);
            if (heapHandle == IntPtr.Zero)
            {
                error = "GetProcessHeap returned null handle.";
                return false;
            }

            object[] haParams = { (IntPtr)heapHandle, (uint)NativeDeclarations.HeapAllocFlags.HEAP_ZERO_MEMORY, (uint)this.global_buffer_size };
            IntPtr mem = Generic.InvokeFunc<IntPtr>(Resolver.GetFunc("ha"), typeof(HaDelegate), ref haParams);
            if (mem == IntPtr.Zero)
            {
                error = "HeapAlloc failed for global_buffer.";
                return false;
            }

            Marshal.WriteIntPtr(symbolAddr, mem);
            this.global_buffer = symbolAddr;
            return true;
        }

        private bool TryInitArgumentBuffer(IMAGE_SYMBOL symbol, byte[] serialisedArgs, out string error)
        {
            if (!TryGetSymbolAddress(symbol, out IntPtr symbolAddr, out error))
            {
                return false;
            }

            if (serialisedArgs.Length == 0)
            {
                Marshal.WriteIntPtr(symbolAddr, IntPtr.Zero);
                return true;
            }

            object[] vaParams =
            {
                IntPtr.Zero,
                (uint)serialisedArgs.Length,
                NativeDeclarations.MEM_COMMIT | NativeDeclarations.MEM_RESERVE,
                NativeDeclarations.PAGE_READWRITE
            };
            this.argument_buffer = Generic.InvokeFunc<nint>(Resolver.GetFunc("va"), typeof(VaDelegate), ref vaParams);
            if (this.argument_buffer == IntPtr.Zero)
            {
                error = "VirtualAlloc failed for argument_buffer.";
                return false;
            }

            Marshal.Copy(serialisedArgs, 0, this.argument_buffer, serialisedArgs.Length);
            Marshal.WriteIntPtr(symbolAddr, this.argument_buffer);
            return true;
        }

        public bool StitchEntry(string entryName, out string error)
        {
            error = string.Empty;
            string expectedName = this.helperPrefix + entryName;

            for (int i = 0; i < this.symbols.Count; i++)
            {
                IMAGE_SYMBOL symbol = this.symbols[i];
                string symbolName = this.symbolNames[i];
                i += symbol.NumberofAuxSymbols;

                if (!string.Equals(symbolName, expectedName, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!TryGetSymbolAddress(symbol, out IntPtr entry, out error))
                {
                    return false;
                }

                if (!this.iat.Update(InternalDllName, entryName, entry, out error))
                {
                    return false;
                }

                return true;
            }

            error = $"Unable to find entry point {entryName}";
            return false;
        }

        public void Dispose()
        {
            if (this.disposed)
            {
                return;
            }
            this.disposed = true;

            // global_buffer must be cleared before the COFF memory because its pointer lives inside the COFF.
            if (this.global_buffer != IntPtr.Zero && this.global_buffer_size_ptr != IntPtr.Zero)
            {
                IntPtr outputAddr = Marshal.ReadIntPtr(this.global_buffer);
                int outputSize = Marshal.ReadInt32(this.global_buffer_size_ptr);

                if (outputAddr != IntPtr.Zero)
                {
                    if (outputSize > 0)
                    {
                        NativeDeclarations.ZeroMemory(outputAddr, outputSize);
                    }

                    object[] gphParams = Array.Empty<object>();
                    nint heapHandle = Generic.InvokeFunc<nint>(Resolver.GetFunc("gph"), typeof(GphDelegate), ref gphParams);
                    if (heapHandle != IntPtr.Zero)
                    {
                        object[] hfParams = { (IntPtr)heapHandle, (uint)0, outputAddr };
                        Generic.InvokeFunc<bool>(Resolver.GetFunc("hf"), typeof(HfDelegate), ref hfParams);
                    }
                }

                this.global_buffer = IntPtr.Zero;
                this.global_buffer_size_ptr = IntPtr.Zero;
            }

            if (this.argument_buffer != IntPtr.Zero)
            {
                if (this.argument_buffer_size > 0)
                {
                    NativeDeclarations.ZeroMemory(this.argument_buffer, this.argument_buffer_size);
                }

                object[] vfParams = { this.argument_buffer, (uint)0, NativeDeclarations.MEM_RELEASE };
                Generic.InvokeFunc<bool>(Resolver.GetFunc("vf"), typeof(VfDelegate), ref vfParams);
                this.argument_buffer = IntPtr.Zero;
            }

            if (this.base_addr != IntPtr.Zero)
            {
                foreach (SectionAllocation alloc in this.allocations)
                {
                    uint oldProtect = 0;
                    object[] vpParams = { alloc.Address, (UIntPtr)alloc.Size, NativeDeclarations.PAGE_READWRITE, oldProtect };
                    if (Generic.InvokeFunc<bool>(Resolver.GetFunc("vp"), typeof(VpDelegate), ref vpParams))
                    {
                        NativeDeclarations.ZeroMemory(alloc.Address, alloc.Size);
                    }
                }

                object[] vfParams2 = { this.base_addr, (uint)0, NativeDeclarations.MEM_RELEASE };
                Generic.InvokeFunc<bool>(Resolver.GetFunc("vf"), typeof(VfDelegate), ref vfParams2);
                this.base_addr = IntPtr.Zero;
            }
        }

        private bool ResolveRelocs(MemoryStream stream, BinaryReader reader, IMAGE_SECTION_HEADER sectionHeader, out string error)
        {
            error = string.Empty;
            if (sectionHeader.NumberOfRelocations == 0)
            {
                return true;
            }

            int relocSize = Marshal.SizeOf<IMAGE_RELOCATION>();
            long relocsEnd = (long)sectionHeader.PointerToRelocations + (long)sectionHeader.NumberOfRelocations * relocSize;
            if (relocsEnd > stream.Length)
            {
                error = "Truncated COFF file: relocations extend past end of file.";
                return false;
            }

            stream.Seek(sectionHeader.PointerToRelocations, SeekOrigin.Begin);

            for (int i = 0; i < sectionHeader.NumberOfRelocations; i++)
            {
                IMAGE_RELOCATION reloc = Deserialize<IMAGE_RELOCATION>(reader.ReadBytes(relocSize));

                if (reloc.SymbolTableIndex >= (uint)this.symbols.Count)
                {
                    error = $"Unable to parse relocation # {i + 1} symbol table index - {reloc.SymbolTableIndex}";
                    return false;
                }

                int symIdx = (int)reloc.SymbolTableIndex;
                IMAGE_SYMBOL relocSymbol = this.symbols[symIdx];
                string symbolName = this.symbolNames[symIdx];
                IntPtr relocLocation = new IntPtr(this.base_addr.ToInt64() + sectionHeader.PointerToRawData + reloc.VirtualAddress);

                bool ok = relocSymbol.SectionNumber == IMAGE_SECTION_NUMBER.IMAGE_SYM_UNDEFINED
                    ? ResolveExternalReloc(reloc, symbolName, relocLocation, out error)
                    : ResolveInternalReloc(reloc, relocSymbol, relocLocation, out error);

                if (!ok)
                {
                    return false;
                }
            }

            return true;
        }

        private bool ResolveExternalReloc(IMAGE_RELOCATION reloc, string symbolName, IntPtr relocLocation, out string error)
        {
            error = string.Empty;
            if (!symbolName.StartsWith(this.importPrefix, StringComparison.Ordinal))
            {
                error = $"Undefined non-import symbol: {symbolName}";
                return false;
            }

            string cleanName = StripPrefix(symbolName, this.importPrefix);
            IntPtr funcAddr;

            if (cleanName.StartsWith("Beacon", StringComparison.Ordinal) ||
                cleanName.StartsWith("toWideChar", StringComparison.Ordinal))
            {
                if (string.Equals(cleanName, BeaconWakeupSymbol, StringComparison.Ordinal) ||
                    string.Equals(cleanName, BeaconGetStopJobEventSymbol, StringComparison.Ordinal))
                {
                    this.UsesAsyncApis = true;
                }

                funcAddr = this.iat.Resolve(InternalDllName, cleanName);
            }
            else if (symbolName == this.importPrefix + this.entrySymbol)
            {
                funcAddr = this.iat.Add(InternalDllName, this.entrySymbol, IntPtr.Zero);
            }
            else
            {
                string dllName;
                string funcName;
                int sep = cleanName.IndexOf('$');
                if (sep >= 0)
                {
                    dllName = cleanName.Substring(0, sep);
                    funcName = cleanName.Substring(sep + 1).Split('@')[0];
                    if (string.IsNullOrEmpty(dllName) || string.IsNullOrEmpty(funcName))
                    {
                        error = $"Unable to parse function name {symbolName} as DLL$FUNCTION while processing relocations";
                        return false;
                    }
                }
                else
                {
                    dllName = "KERNEL32";
                    funcName = cleanName.Split('@')[0];
                }

                funcAddr = this.iat.Resolve(dllName, funcName);
            }

            if (funcAddr == IntPtr.Zero)
            {
                error = this.iat.LastError ?? $"Unable to resolve symbol {symbolName}";
                return false;
            }

            if (reloc.Type != IMAGE_RELOCATION_TYPE.IMAGE_REL_AMD64_REL32)
            {
                error = $"Unable to process function relocation type {reloc.Type} - please file a bug report.";
                return false;
            }

            return TryWriteRel32(relocLocation, funcAddr.ToInt64(), bias: 4, out error);
        }

        private bool ResolveInternalReloc(IMAGE_RELOCATION reloc, IMAGE_SYMBOL relocSymbol, IntPtr relocLocation, out string error)
        {
            error = string.Empty;
            if (reloc.Type == IMAGE_RELOCATION_TYPE.IMAGE_REL_AMD64_ABSOLUTE)
            {
                return true;
            }

            if (!TryGetSymbolAddress(relocSymbol, out IntPtr symbolAddr, out error))
            {
                return false;
            }

            switch (reloc.Type)
            {
                case IMAGE_RELOCATION_TYPE.IMAGE_REL_AMD64_ADDR64:
                {
                    long addend = Marshal.ReadInt64(relocLocation);
                    Marshal.WriteInt64(relocLocation, addend + symbolAddr.ToInt64());
                    return true;
                }
                case IMAGE_RELOCATION_TYPE.IMAGE_REL_AMD64_ADDR32:
                {
                    int addend = Marshal.ReadInt32(relocLocation);
                    long target = addend + symbolAddr.ToInt64();
                    Marshal.WriteInt32(relocLocation, unchecked((int)target));
                    return true;
                }
                case IMAGE_RELOCATION_TYPE.IMAGE_REL_AMD64_ADDR32NB:
                {
                    int addend = Marshal.ReadInt32(relocLocation);
                    long rva = addend + (symbolAddr.ToInt64() - this.base_addr.ToInt64());
                    Marshal.WriteInt32(relocLocation, unchecked((int)rva));
                    return true;
                }
                case IMAGE_RELOCATION_TYPE.IMAGE_REL_AMD64_REL32:
                case IMAGE_RELOCATION_TYPE.IMAGE_REL_AMD64_REL32_1:
                case IMAGE_RELOCATION_TYPE.IMAGE_REL_AMD64_REL32_2:
                case IMAGE_RELOCATION_TYPE.IMAGE_REL_AMD64_REL32_3:
                case IMAGE_RELOCATION_TYPE.IMAGE_REL_AMD64_REL32_4:
                case IMAGE_RELOCATION_TYPE.IMAGE_REL_AMD64_REL32_5:
                {
                    int addend = Marshal.ReadInt32(relocLocation);
                    int bias = 4 + ((int)reloc.Type - (int)IMAGE_RELOCATION_TYPE.IMAGE_REL_AMD64_REL32);
                    return TryWriteRel32(relocLocation, addend + symbolAddr.ToInt64(), bias, out error);
                }
                default:
                    error = $"Unhandled relocation type {reloc.Type} - please file a bug report";
                    return false;
            }
        }

        private static bool TryWriteRel32(IntPtr relocLocation, long targetAddr, int bias, out string error)
        {
            long delta = targetAddr - (relocLocation.ToInt64() + bias);
            if (delta < int.MinValue || delta > int.MaxValue)
            {
                error = $"REL32 relocation out of 32-bit range (delta: 0x{delta:X}).";
                return false;
            }

            Marshal.WriteInt32(relocLocation, (int)delta);
            error = string.Empty;
            return true;
        }

        private bool TryGetSymbolAddress(IMAGE_SYMBOL symbol, out IntPtr address, out string error)
        {
            int sectionIndex = (int)symbol.SectionNumber - 1;
            if (sectionIndex < 0 || sectionIndex >= this.sectionHeaders.Count)
            {
                address = IntPtr.Zero;
                error = $"Symbol references invalid section number {(short)symbol.SectionNumber}.";
                return false;
            }

            address = new IntPtr(this.base_addr.ToInt64() + this.sectionHeaders[sectionIndex].PointerToRawData + symbol.Value);
            error = string.Empty;
            return true;
        }

        private static string StripPrefix(string value, string prefix)
        {
            return !string.IsNullOrEmpty(prefix) && value.StartsWith(prefix, StringComparison.Ordinal)
                ? value.Substring(prefix.Length)
                : value;
        }

        private static T Deserialize<T>(byte[] array) where T : struct
        {
            int structSize = Marshal.SizeOf<T>();
            if (array.Length < structSize)
            {
                throw new InvalidDataException($"Buffer too small for {typeof(T).Name}: expected {structSize} bytes, got {array.Length}.");
            }

            GCHandle handle = GCHandle.Alloc(array, GCHandleType.Pinned);
            try
            {
                return Marshal.PtrToStructure<T>(handle.AddrOfPinnedObject());
            }
            finally
            {
                handle.Free();
            }
        }
    }
}
