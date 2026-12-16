using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Invoker.Dynamic
{
    public static class Resolver
    {
        private static long key = 0x617468656E61;
        public static Dictionary<string, string> map = new Dictionary<string, string>()
        {
            { "k32", "A63CBAF3BECF39638EEBC81A422A5D00" }, //kernel32
            { "ntd", "532FBE7D503E25FEDC8544721B744E16" }, //ntdll
            { "va", "099F8A295CEEBF8CA978C7F2D3C29C65" }, //VirtualAlloc
            { "vae", "B0EEE07D4F1EA12B868089343F9264C6" }, //VirtualAllocEx
            { "vf", "D722A173EFC826FCE170ED01CC916CB3" }, //VirtualFree
            { "vp", "784C68EEDB2E6D5931063D5348864AAD" }, //VirtualProtect
            { "gph", "32452BC4AE881B3A1279C19A45099F5E" }, //GetProcessHeap
            { "ha", "CE6048200D37496CFE1BDBD19A4A9D2E" }, //HeapAlloc
            { "zm", "226EED5D120F609602B78F22C80030F5" }, //ZeroMemory
            { "hf", "E93A16787682A99D492C316DF0C6C375" }, //HeapFree
            { "ll", "279B58F6D204CE72F758F09F4DFDCDA6" }, //LoadLibrary
            { "gpa", "96D9BE88669FB6C925C85443F50CC504" }, //GetProcAddress
            { "ct", "20CA65BB9E60472587684C28113B8DA8" }, //CreateThread
            { "wpm", "A7592F86BEF17E2705EE75EFA81EF52B" }, //WriteProcessMemory
            { "ncs", "F02C007B9EA8335BDD3ED4A0CCA00C19" }, //NtCreateSection
            { "nmvos", "40D0EA186AB9C28518E31DBF4149F653" }, //NtMapViewOfSection
            { "rcut", "ACCEA385032CC00E5FA4B2A5EC57C8F3" }, //RtlCreateUserThread
            { "wfso", "594EB168A04D43B9EFB78E57998517C6" }, //WaitForSingleObject
            { "gect", "BBE43BEDC9085A8458895E7884F7FCF9"}, //GetExitCodeThread
            { "crt", "D2CF12547B8E0297710F0C1B7A6B8174" }, //CreateRemoteThread
            { "aa32", "913D4B11CDB00C2A4496782D97EF10EE" }, //advapi32
            { "lgu", "38E3C832D929A0FAAAF6D58E8B2A1641" }, //LogonUserExA
            { "opt", "FC4C07508BF0023D72BF05F30D8A54A0" }, //OpenProcessToken
            { "dte", "D16B373A40378BEA7C6E917480D4DF6E" }, //DuplicateTokenEx
            { "ch", "A009186409957CF0C8AB5FD6D5451A25" }, //CloseHandle
            { "gcti", "9DF4CEF5B9AD88BF8DB22B3A55740BA0" }, //GetCurrentThreadId
            { "gtd", "FDDA0655F257BC104013F4585240844D" }, //GetThreadDesktop
            { "edw", "5C53FACAC1E9A77D73E45CCC7BFC316F" }, //EnumDesktopWindows
            { "u32", "C78C188F542FC7A0D09D48988EB553E2" }, //user32.dll


        };
        private static readonly ConcurrentDictionary<string, IntPtr> entries = new();

        public static bool TryResolveFuncs(List<string> funcs, string module, out string err)
        {
            err = string.Empty;

            if (string.IsNullOrEmpty(module))
            {
                err = "Module name cannot be null or empty.";
                return false;
            }

            if (funcs is null)
            {
                err = "Function list cannot be null.";
                return false;
            }

            if (!entries.TryGetValue(module, out IntPtr modulePtr))
            {
                if (!map.TryGetValue(module, out string? moduleHash))
                {
                    err = $"Module '{module}' is not registered in the resolver map.";
                    return false;
                }

                try
                {
                    modulePtr = Generic.GetLoadedModulePtr(moduleHash, key);
                }
                catch (Exception e)
                {
                    err = $"Failed to resolve module {module}. Error:\r\n{e}";
                    return false;
                }

                if (modulePtr == IntPtr.Zero)
                {
                    err = $"Module '{module}' could not be found in loaded modules.";
                    return false;
                }

                entries.TryAdd(module, modulePtr);
            }

            foreach (var func in funcs)
            {
                if (entries.ContainsKey(func))
                {
                    continue;
                }

                if (!map.TryGetValue(func, out string? funcHash))
                {
                    err = $"Function '{func}' is not registered in the resolver map.";
                    return false;
                }

                try
                {
                    IntPtr funcPtr = Generic.GetExportAddr(modulePtr, funcHash, key);

                    if (funcPtr == IntPtr.Zero)
                    {
                        err = $"Function '{func}' in module '{module}' resolved to a null pointer.";
                        return false;
                    }

                    entries.TryAdd(func, funcPtr);
                }
                catch (Exception e)
                {
                    err = string.Format("Failed to resolve function {0} in module {1}. Error:\r\n{2}", func, module, e.ToString());
                    return false;
                }
            }

            return true;
        }

        public static IntPtr GetFunc(string name)
        {
            return entries.TryGetValue(name, out var ptr) ? ptr : IntPtr.Zero;
        }
    }
}
