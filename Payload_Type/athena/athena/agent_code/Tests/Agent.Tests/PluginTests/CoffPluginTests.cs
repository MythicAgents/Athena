using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Agent.Managers;
using Agent.Utilities;
using Microsoft.Win32.SafeHandles;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class CoffPluginTests
    {
        private static ServerJob MakeJob(object parameters, string taskId = "coff-1")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = "coff",
                parameters = JsonSerializer.Serialize(parameters),
            });
        }

        /// <summary>
        /// Builds a minimal x64 COFF object file exercising:
        /// - Non-zero symbol value (helper_fn at .text+0x30)
        /// - External IAT REL32 (__imp_BeaconOutput)
        /// - Internal REL32 (.rdata) and REL32_4 (.bss with PointerToRawData == 0)
        /// - Auxiliary symbol record with a poison string-table offset (must be skipped)
        /// </summary>
        private static byte[] BuildTestCoffX64()
        {
            const ushort MachineAmd64 = 0x8664;
            const uint ScnText = 0x60000020;  // CODE | EXECUTE | READ
            const uint ScnRdata = 0x40000040; // INITIALIZED_DATA | READ
            const uint ScnBss = 0xC0000080;   // UNINITIALIZED_DATA | READ | WRITE
            const ushort RelAmd64Rel32 = 0x0004;
            const ushort RelAmd64Rel32_4 = 0x0008;

            // .text:
            // 0x00: 48 83 EC 28                sub rsp, 0x28
            // 0x04: E8 00 00 00 00             call helper_fn          (reloc @ 0x05 -> sym 3, REL32)
            // 0x09: 31 C9                      xor ecx, ecx
            // 0x0B: 48 8D 15 00 00 00 00       lea rdx, [rip+msg]      (reloc @ 0x0E -> sym 1, REL32)
            // 0x12: 41 B8 0C 00 00 00          mov r8d, 12
            // 0x18: FF 15 00 00 00 00          call [rip+BeaconOutput] (reloc @ 0x1A -> sym 5, REL32)
            // 0x1E: 48 83 C4 28                add rsp, 0x28
            // 0x22: C3                         ret
            // 0x23..0x2F: 90 * 13              nop padding
            // 0x30: C7 05 00 00 00 00 78563412 mov dword ptr [rip+bss], 0x12345678 (reloc @ 0x32 -> sym 4, REL32_4)
            // 0x3A: C3                         ret
            byte[] text = new byte[0x3B];
            byte[] goCode =
            {
                0x48, 0x83, 0xEC, 0x28,
                0xE8, 0x00, 0x00, 0x00, 0x00,
                0x31, 0xC9,
                0x48, 0x8D, 0x15, 0x00, 0x00, 0x00, 0x00,
                0x41, 0xB8, 0x0C, 0x00, 0x00, 0x00,
                0xFF, 0x15, 0x00, 0x00, 0x00, 0x00,
                0x48, 0x83, 0xC4, 0x28,
                0xC3,
            };
            Buffer.BlockCopy(goCode, 0, text, 0, goCode.Length);
            for (int i = goCode.Length; i < 0x30; i++)
            {
                text[i] = 0x90;
            }
            byte[] helperCode = { 0xC7, 0x05, 0x00, 0x00, 0x00, 0x00, 0x78, 0x56, 0x34, 0x12, 0xC3 };
            Buffer.BlockCopy(helperCode, 0, text, 0x30, helperCode.Length);

            byte[] rdata = Encoding.ASCII.GetBytes("COFF_TEST_OK\0");

            // String table: 4-byte total size prefix followed by null-terminated strings
            byte[] strHelper = Encoding.ASCII.GetBytes("helper_fn\0");
            byte[] strBeaconOutput = Encoding.ASCII.GetBytes("__imp_BeaconOutput\0");
            uint offHelper = 4;
            uint offBeaconOutput = 4 + (uint)strHelper.Length;
            uint stringTableSize = 4 + (uint)strHelper.Length + (uint)strBeaconOutput.Length;

            // Layout offsets
            const uint fileHeaderSize = 20;
            const uint sectionHeaderSize = 40;
            const uint numSections = 3;
            const uint relocSize = 10;
            const uint numRelocs = 4;
            const uint numSymbols = 6;

            uint textRawOffset = fileHeaderSize + numSections * sectionHeaderSize; // 140
            uint rdataRawOffset = textRawOffset + (uint)text.Length;
            uint relocsOffset = rdataRawOffset + (uint)rdata.Length;
            uint symTableOffset = relocsOffset + numRelocs * relocSize;

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

            // IMAGE_FILE_HEADER (20 bytes)
            bw.Write(MachineAmd64);
            bw.Write((ushort)numSections);
            bw.Write(0u); // TimeDateStamp
            bw.Write(symTableOffset);
            bw.Write(numSymbols);
            bw.Write((ushort)0); // SizeOfOptionalHeader
            bw.Write((ushort)0); // Characteristics

            // Section 1: .text
            WriteSectionHeader(bw, ".text", (uint)text.Length, textRawOffset, relocsOffset, (ushort)numRelocs, ScnText);
            // Section 2: .rdata
            WriteSectionHeader(bw, ".rdata", (uint)rdata.Length, rdataRawOffset, 0, 0, ScnRdata);
            // Section 3: .bss (uninitialized: PointerToRawData == 0, SizeOfRawData == 16)
            WriteSectionHeader(bw, ".bss", 16u, 0u, 0, 0, ScnBss);

            // Raw section data
            bw.Write(text);
            bw.Write(rdata);

            // Relocations for .text (4 * 10 bytes)
            WriteReloc(bw, 0x05u, 3u, RelAmd64Rel32);   // call helper_fn
            WriteReloc(bw, 0x0Eu, 1u, RelAmd64Rel32);   // lea rdx, [rip+.rdata]
            WriteReloc(bw, 0x1Au, 5u, RelAmd64Rel32);   // call [rip+__imp_BeaconOutput]
            WriteReloc(bw, 0x32u, 4u, RelAmd64Rel32_4); // mov dword ptr [rip+.bss], 0x12345678

            // Symbol table (6 * 18 bytes)
            WriteShortSymbol(bw, "go", 0u, 1, 0x20, 2, 0);
            WriteShortSymbol(bw, ".rdata", 0u, 2, 0x00, 3, 1);
            // Index 2: Auxiliary symbol with zeroed first 4 bytes and poison offset 0xDEADBEEF
            bw.Write(0u);
            bw.Write(0xDEADBEEFu);
            bw.Write(new byte[10]);
            WriteLongSymbol(bw, offHelper, 0x30u, 1, 0x20, 2, 0);
            WriteShortSymbol(bw, ".bss", 0u, 3, 0x00, 3, 0);
            WriteLongSymbol(bw, offBeaconOutput, 0u, 0, 0x00, 2, 0);

            // String table
            bw.Write(stringTableSize);
            bw.Write(strHelper);
            bw.Write(strBeaconOutput);

            bw.Flush();
            return ms.ToArray();
        }

        private static void WriteSectionHeader(BinaryWriter bw, string name, uint rawSize, uint rawPtr, uint relocPtr, ushort numRelocs, uint characteristics)
        {
            byte[] nameBytes = new byte[8];
            Encoding.ASCII.GetBytes(name, 0, Math.Min(name.Length, 8), nameBytes, 0);
            bw.Write(nameBytes);
            bw.Write(0u); // PhysicalAddressVirtualSize
            bw.Write(0u); // VirtualAddress
            bw.Write(rawSize);
            bw.Write(rawPtr);
            bw.Write(relocPtr);
            bw.Write(0u); // PointerToLinenumbers
            bw.Write(numRelocs);
            bw.Write((ushort)0); // NumberOfLinenumbers
            bw.Write(characteristics);
        }

        private static void WriteReloc(BinaryWriter bw, uint va, uint symIndex, ushort type)
        {
            bw.Write(va);
            bw.Write(symIndex);
            bw.Write(type);
        }

        private static void WriteShortSymbol(BinaryWriter bw, string name, uint value, short sectionNumber, ushort type, byte storageClass, byte auxCount)
        {
            byte[] nameBytes = new byte[8];
            Encoding.ASCII.GetBytes(name, 0, Math.Min(name.Length, 8), nameBytes, 0);
            bw.Write(nameBytes);
            bw.Write(value);
            bw.Write(sectionNumber);
            bw.Write(type);
            bw.Write(storageClass);
            bw.Write(auxCount);
        }

        private static void WriteLongSymbol(BinaryWriter bw, uint strOffset, uint value, short sectionNumber, ushort type, byte storageClass, byte auxCount)
        {
            bw.Write(0u);
            bw.Write(strOffset);
            bw.Write(value);
            bw.Write(sectionNumber);
            bw.Write(type);
            bw.Write(storageClass);
            bw.Write(auxCount);
        }

        [TestMethod]
        public async Task CoffPlugin_ExecutesSyntheticX64CoffAndCapturesOutput()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !Environment.Is64BitProcess)
            {
                Assert.Inconclusive("x64 Windows required to execute x64 COFF test.");
            }

            // Arrange
            var mm = new MessageManager(new TestLogger());
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("coff");
            Assert.IsNotNull(plugin, "Failed to load coff plugin.");

            byte[] coffBytes = BuildTestCoffX64();
            using var job = MakeJob(new Dictionary<string, string>
            {
                ["asm"] = Convert.ToBase64String(coffBytes),
                ["functionName"] = "go",
                ["arguments"] = string.Empty,
                ["timeout"] = "10",
            }, taskId: "coff-ok-1");

            // Act
            await plugin.Execute(job);

            // Assert
            GetTasking? payload = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
            Assert.IsNotNull(payload?.responses);
            Assert.AreEqual(1, payload.responses.Count);

            TaskResponse? resp = JsonSerializer.Deserialize<TaskResponse>(payload.responses[0]);
            Assert.IsNotNull(resp);
            Assert.IsTrue(resp.completed);
            Assert.AreNotEqual("error", resp.status, $"Unexpected error: {resp.user_output}");

            using JsonDocument doc = JsonDocument.Parse(resp.user_output);
            Assert.IsTrue(doc.RootElement.GetProperty("success").GetBoolean());
            Assert.AreEqual(0, doc.RootElement.GetProperty("exit_code").GetInt32());
            StringAssert.Contains(doc.RootElement.GetProperty("output").GetString(), "COFF_TEST_OK");
        }

        [TestMethod]
        public async Task CoffPlugin_RejectsTruncatedCoffCleanly()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !Environment.Is64BitProcess)
            {
                Assert.Inconclusive("x64 Windows required.");
            }

            // Arrange
            var mm = new MessageManager(new TestLogger());
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("coff");
            Assert.IsNotNull(plugin);

            using var job = MakeJob(new Dictionary<string, string>
            {
                ["asm"] = Convert.ToBase64String(new byte[] { 0x64, 0x86, 0x01, 0x00 }),
                ["functionName"] = "go",
            }, taskId: "coff-bad-1");

            // Act
            await plugin.Execute(job);

            // Assert
            GetTasking? payload = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
            Assert.IsNotNull(payload?.responses);
            TaskResponse? resp = JsonSerializer.Deserialize<TaskResponse>(payload.responses[0]);
            Assert.IsNotNull(resp);
            Assert.AreEqual("error", resp.status);
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out SafeAccessTokenHandle tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DuplicateTokenEx(
            SafeAccessTokenHandle hExistingToken,
            uint dwDesiredAccess,
            IntPtr lpTokenAttributes,
            int impersonationLevel,
            int tokenType,
            out SafeAccessTokenHandle phNewToken);

        private static byte[] BuildImpersonationCheckCoffX64()
        {
            const ushort MachineAmd64 = 0x8664;
            const uint ScnText = 0x60000020;
            const uint ScnRdata = 0x40000040;
            const ushort RelAmd64Rel32 = 0x0004;

            byte[] text =
            {
                0x48, 0x83, 0xEC, 0x38,                         // 0x00: sub rsp, 0x38
                0x48, 0xC7, 0x44, 0x24, 0x20, 0x00, 0x00, 0x00, 0x00, // 0x04: mov qword ptr [rsp+0x20], 0
                0x48, 0xC7, 0xC1, 0xFE, 0xFF, 0xFF, 0xFF,       // 0x0D: mov rcx, -2
                0xBA, 0x08, 0x00, 0x00, 0x00,                   // 0x14: mov edx, 8 (TOKEN_QUERY)
                0x41, 0xB8, 0x01, 0x00, 0x00, 0x00,             // 0x19: mov r8d, 1 (TRUE)
                0x4C, 0x8D, 0x4C, 0x24, 0x20,                   // 0x1F: lea r9, [rsp+0x20]
                0xFF, 0x15, 0x00, 0x00, 0x00, 0x00,             // 0x24: call [rip+__imp_ADVAPI32$OpenThreadToken]
                0x85, 0xC0,                                     // 0x2A: test eax, eax
                0x74, 0x22,                                     // 0x2C: jz not_imp (0x50)
                0x48, 0x8B, 0x4C, 0x24, 0x20,                   // 0x2E: mov rcx, [rsp+0x20]
                0xFF, 0x15, 0x00, 0x00, 0x00, 0x00,             // 0x33: call [rip+__imp_KERNEL32$CloseHandle]
                0x31, 0xC9,                                     // 0x39: xor ecx, ecx
                0x48, 0x8D, 0x15, 0x00, 0x00, 0x00, 0x00,       // 0x3B: lea rdx, [rip+msg_ok]
                0x41, 0xB8, 0x0F, 0x00, 0x00, 0x00,             // 0x42: mov r8d, 15
                0xFF, 0x15, 0x00, 0x00, 0x00, 0x00,             // 0x48: call [rip+__imp_BeaconOutput]
                0xEB, 0x15,                                     // 0x4E: jmp done (0x65)
                0x31, 0xC9,                                     // 0x50: xor ecx, ecx
                0x48, 0x8D, 0x15, 0x00, 0x00, 0x00, 0x00,       // 0x52: lea rdx, [rip+msg_no]
                0x41, 0xB8, 0x10, 0x00, 0x00, 0x00,             // 0x59: mov r8d, 16
                0xFF, 0x15, 0x00, 0x00, 0x00, 0x00,             // 0x5F: call [rip+__imp_BeaconOutput]
                0x48, 0x83, 0xC4, 0x38,                         // 0x65: add rsp, 0x38
                0xC3,                                           // 0x69: ret
            };

            byte[] msgOk = Encoding.ASCII.GetBytes("IMPERSONATED_OK\0");
            byte[] msgNo = Encoding.ASCII.GetBytes("NO_IMPERSONATION\0");
            byte[] rdata = new byte[msgOk.Length + msgNo.Length];
            Buffer.BlockCopy(msgOk, 0, rdata, 0, msgOk.Length);
            Buffer.BlockCopy(msgNo, 0, rdata, msgOk.Length, msgNo.Length);

            byte[] strOpenThreadToken = Encoding.ASCII.GetBytes("__imp_ADVAPI32$OpenThreadToken\0");
            byte[] strCloseHandle = Encoding.ASCII.GetBytes("__imp_KERNEL32$CloseHandle\0");
            byte[] strBeaconOutput = Encoding.ASCII.GetBytes("__imp_BeaconOutput\0");

            uint offOpenThreadToken = 4;
            uint offCloseHandle = offOpenThreadToken + (uint)strOpenThreadToken.Length;
            uint offBeaconOutput = offCloseHandle + (uint)strCloseHandle.Length;
            uint stringTableSize = offBeaconOutput + (uint)strBeaconOutput.Length;

            const uint fileHeaderSize = 20;
            const uint sectionHeaderSize = 40;
            const uint numSections = 2;
            const uint relocSize = 10;
            const uint numRelocs = 6;
            const uint numSymbols = 6;

            uint textRawOffset = fileHeaderSize + numSections * sectionHeaderSize;
            uint rdataRawOffset = textRawOffset + (uint)text.Length;
            uint relocsOffset = rdataRawOffset + (uint)rdata.Length;
            uint symTableOffset = relocsOffset + numRelocs * relocSize;

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

            bw.Write(MachineAmd64);
            bw.Write((ushort)numSections);
            bw.Write(0u);
            bw.Write(symTableOffset);
            bw.Write(numSymbols);
            bw.Write((ushort)0);
            bw.Write((ushort)0);

            WriteSectionHeader(bw, ".text", (uint)text.Length, textRawOffset, relocsOffset, (ushort)numRelocs, ScnText);
            WriteSectionHeader(bw, ".rdata", (uint)rdata.Length, rdataRawOffset, 0, 0, ScnRdata);

            bw.Write(text);
            bw.Write(rdata);

            WriteReloc(bw, 0x26u, 2u, RelAmd64Rel32);
            WriteReloc(bw, 0x35u, 3u, RelAmd64Rel32);
            WriteReloc(bw, 0x3Eu, 1u, RelAmd64Rel32);
            WriteReloc(bw, 0x4Au, 4u, RelAmd64Rel32);
            WriteReloc(bw, 0x55u, 5u, RelAmd64Rel32);
            WriteReloc(bw, 0x61u, 4u, RelAmd64Rel32);

            WriteShortSymbol(bw, "go", 0u, 1, 0x20, 2, 0);
            WriteShortSymbol(bw, ".rdata", 0u, 2, 0x00, 3, 0);
            WriteLongSymbol(bw, offOpenThreadToken, 0u, 0, 0x00, 2, 0);
            WriteLongSymbol(bw, offCloseHandle, 0u, 0, 0x00, 2, 0);
            WriteLongSymbol(bw, offBeaconOutput, 0u, 0, 0x00, 2, 0);
            WriteShortSymbol(bw, "msg_no", (uint)msgOk.Length, 2, 0x00, 3, 0);

            bw.Write(stringTableSize);
            bw.Write(strOpenThreadToken);
            bw.Write(strCloseHandle);
            bw.Write(strBeaconOutput);

            bw.Flush();
            return ms.ToArray();
        }

        [TestMethod]
        public async Task CoffPlugin_PreservesThreadImpersonationTokenInBofThread()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !Environment.Is64BitProcess)
            {
                Assert.Inconclusive("x64 Windows required to execute x64 COFF impersonation test.");
            }

            const uint TokenDuplicate = 0x0002;
            const uint TokenQuery = 0x0008;
            const uint TokenAllDesiredAccess = 0x02000000; // MAXIMUM_ALLOWED
            const int SecurityImpersonation = 2;
            const int TokenImpersonation = 2;

            var mm = new MessageManager(new TestLogger());
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("coff");
            Assert.IsNotNull(plugin, "Failed to load coff plugin.");

            string coffB64 = Convert.ToBase64String(BuildImpersonationCheckCoffX64());

            // Run without impersonation
            using (var job = MakeJob(new Dictionary<string, string>
            {
                ["asm"] = coffB64,
                ["functionName"] = "go",
                ["arguments"] = string.Empty,
                ["timeout"] = "10",
            }, taskId: "coff-no-imp"))
            {
                await plugin.Execute(job);
            }

            GetTasking? noImpPayload = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
            Assert.IsNotNull(noImpPayload?.responses);
            Assert.AreEqual(1, noImpPayload.responses.Count);
            TaskResponse? noImpResp = JsonSerializer.Deserialize<TaskResponse>(noImpPayload.responses[0]);
            Assert.IsNotNull(noImpResp);
            Assert.AreNotEqual("error", noImpResp.status, $"Unexpected error: {noImpResp.user_output}");
            using (JsonDocument doc = JsonDocument.Parse(noImpResp.user_output))
            {
                Assert.AreEqual(0, doc.RootElement.GetProperty("exit_code").GetInt32());
                StringAssert.Contains(doc.RootElement.GetProperty("output").GetString(), "NO_IMPERSONATION");
            }

            // Duplicate current process token as an impersonation token and run impersonated
            Assert.IsTrue(
                OpenProcessToken(GetCurrentProcess(), TokenDuplicate | TokenQuery, out SafeAccessTokenHandle procToken),
                $"OpenProcessToken failed: {Marshal.GetLastWin32Error()}");
            using (procToken)
            {
                Assert.IsTrue(
                    DuplicateTokenEx(procToken, TokenAllDesiredAccess, IntPtr.Zero, SecurityImpersonation, TokenImpersonation, out SafeAccessTokenHandle impToken),
                    $"DuplicateTokenEx failed: {Marshal.GetLastWin32Error()}");
                using (impToken)
                {
                    using var impJob = MakeJob(new Dictionary<string, string>
                    {
                        ["asm"] = coffB64,
                        ["functionName"] = "go",
                        ["arguments"] = string.Empty,
                        ["timeout"] = "10",
                    }, taskId: "coff-imp");

                    await WindowsIdentity.RunImpersonatedAsync(impToken, () => plugin.Execute(impJob));
                }
            }

            GetTasking? impPayload = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
            Assert.IsNotNull(impPayload?.responses);
            Assert.AreEqual(1, impPayload.responses.Count);
            TaskResponse? impResp = JsonSerializer.Deserialize<TaskResponse>(impPayload.responses[0]);
            Assert.IsNotNull(impResp);
            Assert.AreNotEqual("error", impResp.status, $"Unexpected error: {impResp.user_output}");
            using (JsonDocument doc = JsonDocument.Parse(impResp.user_output))
            {
                Assert.AreEqual(0, doc.RootElement.GetProperty("exit_code").GetInt32());
                StringAssert.Contains(doc.RootElement.GetProperty("output").GetString(), "IMPERSONATED_OK");
            }
        }

        private static byte[] BuildAsyncCoffX64()
        {
            const ushort MachineAmd64 = 0x8664;
            const uint ScnText = 0x60000020;
            const uint ScnRdata = 0x40000040;
            const ushort RelAmd64Rel32 = 0x0004;

            byte[] text =
            {
                0x48, 0x83, 0xEC, 0x28,                         // 0x00: sub rsp, 0x28
                0xFF, 0x15, 0x00, 0x00, 0x00, 0x00,             // 0x04: call [rip+__imp_BeaconGetStopJobEvent]
                0x48, 0x89, 0x44, 0x24, 0x20,                   // 0x0A: mov [rsp+0x20], rax
                0x31, 0xC9,                                     // 0x0F: xor ecx, ecx
                0x48, 0x8D, 0x15, 0x00, 0x00, 0x00, 0x00,       // 0x11: lea rdx, [rip+fmt]
                0x41, 0xB8, 0x07, 0x00, 0x00, 0x00,             // 0x18: mov r8d, 7
                0x4C, 0x8D, 0x0D, 0x0B, 0x00, 0x00, 0x00,       // 0x1E: lea r9, [rip+ok] (.rdata+0x0B)
                0xFF, 0x15, 0x00, 0x00, 0x00, 0x00,             // 0x25: call [rip+__imp_BeaconPrintf]
                0xFF, 0x15, 0x00, 0x00, 0x00, 0x00,             // 0x2B: call [rip+__imp_BeaconWakeup]
                0x48, 0x8B, 0x4C, 0x24, 0x20,                   // 0x31: mov rcx, [rsp+0x20]
                0xBA, 0x10, 0x27, 0x00, 0x00,                   // 0x36: mov edx, 10000
                0xFF, 0x15, 0x00, 0x00, 0x00, 0x00,             // 0x3B: call [rip+__imp_KERNEL32$WaitForSingleObject]
                0x31, 0xC9,                                     // 0x41: xor ecx, ecx
                0x48, 0x8D, 0x15, 0x0E, 0x00, 0x00, 0x00,       // 0x43: lea rdx, [rip+exit_msg] (.rdata+0x0E)
                0x41, 0xB8, 0x0A, 0x00, 0x00, 0x00,             // 0x4A: mov r8d, 10
                0xFF, 0x15, 0x00, 0x00, 0x00, 0x00,             // 0x50: call [rip+__imp_BeaconOutput]
                0x31, 0xC0,                                     // 0x56: xor eax, eax
                0x48, 0x83, 0xC4, 0x28,                         // 0x58: add rsp, 0x28
                0xC3,                                           // 0x5C: ret
            };

            byte[] fmt = Encoding.ASCII.GetBytes("TICK_%d_%s\0");       // offset 0x00 (11 bytes)
            byte[] ok = Encoding.ASCII.GetBytes("OK\0");                // offset 0x0B (3 bytes)
            byte[] exitMsg = Encoding.ASCII.GetBytes("CLEAN_EXIT\0");   // offset 0x0E (11 bytes)
            byte[] rdata = new byte[fmt.Length + ok.Length + exitMsg.Length];
            Buffer.BlockCopy(fmt, 0, rdata, 0, fmt.Length);
            Buffer.BlockCopy(ok, 0, rdata, fmt.Length, ok.Length);
            Buffer.BlockCopy(exitMsg, 0, rdata, fmt.Length + ok.Length, exitMsg.Length);

            byte[] sStop = Encoding.ASCII.GetBytes("__imp_BeaconGetStopJobEvent\0");
            byte[] sPrintf = Encoding.ASCII.GetBytes("__imp_BeaconPrintf\0");
            byte[] sWakeup = Encoding.ASCII.GetBytes("__imp_BeaconWakeup\0");
            byte[] sWfso = Encoding.ASCII.GetBytes("__imp_KERNEL32$WaitForSingleObject\0");
            byte[] sOutput = Encoding.ASCII.GetBytes("__imp_BeaconOutput\0");

            uint offStop = 4;
            uint offPrintf = offStop + (uint)sStop.Length;
            uint offWakeup = offPrintf + (uint)sPrintf.Length;
            uint offWfso = offWakeup + (uint)sWakeup.Length;
            uint offOutput = offWfso + (uint)sWfso.Length;
            uint stringTableSize = offOutput + (uint)sOutput.Length;

            const uint fileHeaderSize = 20;
            const uint sectionHeaderSize = 40;
            const uint numSections = 2;
            const uint relocSize = 10;
            const uint numRelocs = 8;
            const uint numSymbols = 7;

            uint textRawOffset = fileHeaderSize + numSections * sectionHeaderSize;
            uint rdataRawOffset = textRawOffset + (uint)text.Length;
            uint relocsOffset = rdataRawOffset + (uint)rdata.Length;
            uint symTableOffset = relocsOffset + numRelocs * relocSize;

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

            bw.Write(MachineAmd64);
            bw.Write((ushort)numSections);
            bw.Write(0u);
            bw.Write(symTableOffset);
            bw.Write(numSymbols);
            bw.Write((ushort)0);
            bw.Write((ushort)0);

            WriteSectionHeader(bw, ".text", (uint)text.Length, textRawOffset, relocsOffset, (ushort)numRelocs, ScnText);
            WriteSectionHeader(bw, ".rdata", (uint)rdata.Length, rdataRawOffset, 0, 0, ScnRdata);

            bw.Write(text);
            bw.Write(rdata);

            WriteReloc(bw, 0x06u, 2u, RelAmd64Rel32);
            WriteReloc(bw, 0x14u, 1u, RelAmd64Rel32);
            WriteReloc(bw, 0x21u, 1u, RelAmd64Rel32);
            WriteReloc(bw, 0x27u, 3u, RelAmd64Rel32);
            WriteReloc(bw, 0x2Du, 4u, RelAmd64Rel32);
            WriteReloc(bw, 0x3Du, 5u, RelAmd64Rel32);
            WriteReloc(bw, 0x46u, 1u, RelAmd64Rel32);
            WriteReloc(bw, 0x52u, 6u, RelAmd64Rel32);

            WriteShortSymbol(bw, "go", 0u, 1, 0x20, 2, 0);
            WriteShortSymbol(bw, ".rdata", 0u, 2, 0x00, 3, 0);
            WriteLongSymbol(bw, offStop, 0u, 0, 0x00, 2, 0);
            WriteLongSymbol(bw, offPrintf, 0u, 0, 0x00, 2, 0);
            WriteLongSymbol(bw, offWakeup, 0u, 0, 0x00, 2, 0);
            WriteLongSymbol(bw, offWfso, 0u, 0, 0x00, 2, 0);
            WriteLongSymbol(bw, offOutput, 0u, 0, 0x00, 2, 0);

            bw.Write(stringTableSize);
            bw.Write(sStop);
            bw.Write(sPrintf);
            bw.Write(sWakeup);
            bw.Write(sWfso);
            bw.Write(sOutput);

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSleepingCoffX64(uint sleepMs = 30000)
        {
            const ushort MachineAmd64 = 0x8664;
            const uint ScnText = 0x60000020;
            const ushort RelAmd64Rel32 = 0x0004;

            byte[] sleepBytes = BitConverter.GetBytes(sleepMs);
            byte[] text =
            {
                0x48, 0x83, 0xEC, 0x28,                                                 // 0x00: sub rsp, 0x28
                0xB9, sleepBytes[0], sleepBytes[1], sleepBytes[2], sleepBytes[3],       // 0x04: mov ecx, sleepMs
                0xFF, 0x15, 0x00, 0x00, 0x00, 0x00,                                     // 0x09: call [rip+__imp_KERNEL32$Sleep]
                0x31, 0xC0,                                                             // 0x0F: xor eax, eax
                0x48, 0x83, 0xC4, 0x28,                                                 // 0x11: add rsp, 0x28
                0xC3,                                                                   // 0x15: ret
            };

            byte[] sSleep = Encoding.ASCII.GetBytes("__imp_KERNEL32$Sleep\0");
            uint offSleep = 4;
            uint stringTableSize = offSleep + (uint)sSleep.Length;

            const uint fileHeaderSize = 20;
            const uint sectionHeaderSize = 40;
            const uint numSections = 1;
            const uint relocSize = 10;
            const uint numRelocs = 1;
            const uint numSymbols = 2;

            uint textRawOffset = fileHeaderSize + numSections * sectionHeaderSize;
            uint relocsOffset = textRawOffset + (uint)text.Length;
            uint symTableOffset = relocsOffset + numRelocs * relocSize;

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

            bw.Write(MachineAmd64);
            bw.Write((ushort)numSections);
            bw.Write(0u);
            bw.Write(symTableOffset);
            bw.Write(numSymbols);
            bw.Write((ushort)0);
            bw.Write((ushort)0);

            WriteSectionHeader(bw, ".text", (uint)text.Length, textRawOffset, relocsOffset, (ushort)numRelocs, ScnText);
            bw.Write(text);
            WriteReloc(bw, 0x0Bu, 1u, RelAmd64Rel32);

            WriteShortSymbol(bw, "go", 0u, 1, 0x20, 2, 0);
            WriteLongSymbol(bw, offSleep, 0u, 0, 0x00, 2, 0);

            bw.Write(stringTableSize);
            bw.Write(sSleep);

            bw.Flush();
            return ms.ToArray();
        }

        private static List<JsonDocument> ParseNdJsonEvents(string userOutput)
        {
            var docs = new List<JsonDocument>();
            foreach (string line in userOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = line.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    docs.Add(JsonDocument.Parse(trimmed));
                }
            }

            return docs;
        }

        [TestMethod]
        public async Task CoffPlugin_AutoDetectsAsyncCoff_StreamsPrintfWakeupAndStopsViaStopJobEvent()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !Environment.Is64BitProcess)
            {
                Assert.Inconclusive("x64 Windows required to execute async x64 COFF test.");
            }

            // Arrange
            using var mm = new MessageManager(new TestLogger());
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("coff");
            Assert.IsNotNull(plugin, "Failed to load coff plugin.");

            byte[] coffBytes = BuildAsyncCoffX64();
            using var job = MakeJob(new Dictionary<string, string>
            {
                ["asm"] = Convert.ToBase64String(coffBytes),
                ["functionName"] = "go",
                ["arguments"] = string.Empty,
                ["timeout"] = "1",
            }, taskId: "coff-async-1");
            mm.AddJob(job);

            // Wait on proxy signal before starting to verify RequestWakeup wakes sleeping profiles immediately.
            Task wakeupTask = mm.WaitForProxyDataAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            // Act
            Task executeTask = plugin.Execute(job);
            await wakeupTask.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.IsTrue(job.started);
            Assert.IsFalse(executeTask.IsCompleted, "Async COFF should stay active waiting on BeaconGetStopJobEvent.");

            var midEvents = new List<JsonDocument>();
            bool midCompleted = false;
            foreach (string raw in mm.GetTaskResponses())
            {
                TaskResponse? resp = JsonSerializer.Deserialize<TaskResponse>(raw);
                Assert.IsNotNull(resp);
                midCompleted |= resp.completed;
                midEvents.AddRange(ParseNdJsonEvents(resp.user_output));
            }

            Assert.IsFalse(midCompleted, "Async COFF must not complete before stop event is signaled.");
            Assert.IsTrue(midEvents.Any(d => d.RootElement.GetProperty("event").GetString() == "started"));
            Assert.IsTrue(midEvents.Any(d =>
                d.RootElement.GetProperty("event").GetString() == "output" &&
                d.RootElement.GetProperty("output").GetString() == "TICK_7_OK\n"));
            foreach (JsonDocument d in midEvents)
            {
                d.Dispose();
            }

            // Cancel cooperatively via stop job event and await clean shutdown.
            job.cancellationtokensource.Cancel();
            await executeTask.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            var finalEvents = new List<JsonDocument>();
            bool sawCompleted = false;
            foreach (string raw in mm.GetTaskResponses())
            {
                TaskResponse? resp = JsonSerializer.Deserialize<TaskResponse>(raw);
                Assert.IsNotNull(resp);
                sawCompleted |= resp.completed;
                finalEvents.AddRange(ParseNdJsonEvents(resp.user_output));
            }

            try
            {
                Assert.IsTrue(sawCompleted);
                Assert.IsTrue(finalEvents.Any(d =>
                    d.RootElement.GetProperty("event").GetString() == "output" &&
                    (d.RootElement.GetProperty("output").GetString() ?? string.Empty).Contains("CLEAN_EXIT", StringComparison.Ordinal)));

                JsonDocument? doneDoc = finalEvents.FirstOrDefault(d => d.RootElement.GetProperty("event").GetString() == "completed");
                Assert.IsNotNull(doneDoc);
                Assert.AreEqual(0, doneDoc.RootElement.GetProperty("exit_code").GetInt32());
                Assert.IsTrue(doneDoc.RootElement.GetProperty("cancelled").GetBoolean());
                Assert.IsTrue(doneDoc.RootElement.GetProperty("success").GetBoolean());
            }
            finally
            {
                foreach (JsonDocument d in finalEvents)
                {
                    d.Dispose();
                }
            }
        }

        [TestMethod]
        public async Task CoffPlugin_ExplicitAsyncFlag_StreamsStandardCoffAndPreservesImpersonation()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !Environment.Is64BitProcess)
            {
                Assert.Inconclusive("x64 Windows required to execute async x64 COFF impersonation test.");
            }

            const uint TokenDuplicate = 0x0002;
            const uint TokenQuery = 0x0008;
            const uint TokenAllDesiredAccess = 0x02000000;
            const int SecurityImpersonation = 2;
            const int TokenImpersonation = 2;

            // Arrange
            using var mm = new MessageManager(new TestLogger());
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("coff");
            Assert.IsNotNull(plugin, "Failed to load coff plugin.");

            string coffB64 = Convert.ToBase64String(BuildImpersonationCheckCoffX64());
            Assert.IsTrue(
                OpenProcessToken(GetCurrentProcess(), TokenDuplicate | TokenQuery, out SafeAccessTokenHandle procToken),
                $"OpenProcessToken failed: {Marshal.GetLastWin32Error()}");

            // Act
            using (procToken)
            {
                Assert.IsTrue(
                    DuplicateTokenEx(procToken, TokenAllDesiredAccess, IntPtr.Zero, SecurityImpersonation, TokenImpersonation, out SafeAccessTokenHandle impToken),
                    $"DuplicateTokenEx failed: {Marshal.GetLastWin32Error()}");
                using (impToken)
                {
                    using var impJob = MakeJob(new Dictionary<string, string>
                    {
                        ["asm"] = coffB64,
                        ["functionName"] = "go",
                        ["arguments"] = string.Empty,
                        ["async"] = "true",
                    }, taskId: "coff-async-imp");

                    await WindowsIdentity.RunImpersonatedAsync(impToken, () => plugin.Execute(impJob));
                }
            }

            // Assert
            var events = new List<JsonDocument>();
            bool completed = false;
            foreach (string raw in mm.GetTaskResponses())
            {
                TaskResponse? resp = JsonSerializer.Deserialize<TaskResponse>(raw);
                Assert.IsNotNull(resp);
                Assert.AreNotEqual("error", resp.status, $"Unexpected error: {resp.user_output}");
                completed |= resp.completed;
                events.AddRange(ParseNdJsonEvents(resp.user_output));
            }

            try
            {
                Assert.IsTrue(completed);
                Assert.AreEqual("started", events[0].RootElement.GetProperty("event").GetString());
                string combinedOutput = string.Concat(events
                    .Where(d => d.RootElement.GetProperty("event").GetString() == "output")
                    .Select(d => d.RootElement.GetProperty("output").GetString() ?? string.Empty));
                StringAssert.Contains(combinedOutput, "IMPERSONATED_OK");

                JsonDocument doneDoc = events[^1];
                Assert.AreEqual("completed", doneDoc.RootElement.GetProperty("event").GetString());
                Assert.AreEqual(0, doneDoc.RootElement.GetProperty("exit_code").GetInt32());
                Assert.IsFalse(doneDoc.RootElement.GetProperty("cancelled").GetBoolean());
                Assert.IsTrue(doneDoc.RootElement.GetProperty("success").GetBoolean());
            }
            finally
            {
                foreach (JsonDocument d in events)
                {
                    d.Dispose();
                }
            }
        }

        [TestMethod]
        public async Task BofRunner_UncooperativeAsyncCoff_AbandonsThreadCleanlyAfterStopGracePeriod()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !Environment.Is64BitProcess)
            {
                Assert.Inconclusive("x64 Windows required.");
            }

            // Arrange
            var k32Funcs = new List<string> { "va", "vf", "gph", "ha", "hf", "ll", "gpa", "ct", "gect", "wfso", "vp", "ch" };
            Assert.IsTrue(Invoker.Dynamic.Resolver.TryResolveFuncs(k32Funcs, "k32", out string resolveErr), resolveErr);

            byte[] coffBytes = BuildSleepingCoffX64(30000);
            var args = new Dictionary<string, string>
            {
                ["asm"] = Convert.ToBase64String(coffBytes),
                ["functionName"] = "go",
                ["arguments"] = string.Empty,
                ["async"] = "true",
            };

            using var runner = new BofRunner(args) { StopGraceMs = 100 };
            Assert.IsTrue(runner.TryInit(out string initErr), initErr);
            Assert.IsTrue(runner.TryLoadBof(out string loadErr), loadErr);
            Assert.IsTrue(runner.IsAsync);

            using var cts = new CancellationTokenSource();
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<BofRunnerOutput> runTask = runner.RunBofAsync(_ => { }, () => started.TrySetResult(true), cts.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cts.Cancel();
            BofRunnerOutput result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            Assert.IsFalse(result.StartFailed);
            Assert.IsTrue(result.Cancelled);
        }

        [TestMethod]
        public async Task CoffPlugin_SyncTimeout_DetectsWaitTimeoutAndAbandonsThreadCleanly()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !Environment.Is64BitProcess)
            {
                Assert.Inconclusive("x64 Windows required.");
            }

            // Arrange
            var mm = new MessageManager(new TestLogger());
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("coff");
            Assert.IsNotNull(plugin);

            byte[] coffBytes = BuildSleepingCoffX64(30000);
            using var job = MakeJob(new Dictionary<string, string>
            {
                ["asm"] = Convert.ToBase64String(coffBytes),
                ["functionName"] = "go",
                ["arguments"] = string.Empty,
                ["timeout"] = "1",
            }, taskId: "coff-sync-timeout");

            // Act
            await plugin.Execute(job);

            // Assert
            GetTasking? payload = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
            Assert.IsNotNull(payload?.responses);
            Assert.AreEqual(1, payload.responses.Count);
            TaskResponse? resp = JsonSerializer.Deserialize<TaskResponse>(payload.responses[0]);
            Assert.IsNotNull(resp);
            Assert.IsTrue(resp.completed);
            Assert.AreNotEqual("error", resp.status, $"Unexpected error: {resp.user_output}");
            using JsonDocument doc = JsonDocument.Parse(resp.user_output);
            StringAssert.Contains(doc.RootElement.GetProperty("output").GetString(), "BOF timed out after 1 seconds");
        }
    }
}
