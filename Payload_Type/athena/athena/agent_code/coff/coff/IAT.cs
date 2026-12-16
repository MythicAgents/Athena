#define _AMD64
using Invoker.Dynamic;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace Agent
{
    class IAT
    {
        private const int DefaultIatPages = 2;
        private IntPtr iat_addr;
        private int iat_pages;
        private int iat_count;
        private readonly Dictionary<string, IntPtr> iat_entries;
        private delegate IntPtr VaDelegate(IntPtr lpStartAddr, uint size, uint flAllocationType, uint flProtect);
        private delegate bool VfDelegate(IntPtr pAddress, uint size, uint freeType);
        private delegate IntPtr LlDelegate(string lpFileName);
        private delegate IntPtr GPADelegate(IntPtr hModule, string lpProcName);
        private delegate void ZMDelegate(IntPtr dest, int size);
        private delegate bool CTDelegate(IntPtr pAddress, uint size, uint freeType);

        public string? LastError { get; private set; }
        public bool IsInitialized => this.iat_addr != IntPtr.Zero;

        public IAT()
        {
            this.iat_pages = DefaultIatPages;

            object[] vaParams = new object[] { IntPtr.Zero, (uint)(this.iat_pages * Environment.SystemPageSize), NativeDeclarations.MEM_COMMIT, NativeDeclarations.PAGE_EXECUTE_READWRITE };
            this.iat_addr = Generic.InvokeFunc<nint>(Resolver.GetFunc("va"), typeof(VaDelegate), ref vaParams);

            if (this.iat_addr == IntPtr.Zero)
            {
                this.LastError = "Failed to allocate memory for IAT.";
            }

            this.iat_count = 0;
            this.iat_entries = new Dictionary<string, IntPtr>();
        }

        public IntPtr Resolve(string dll_name, string func_name)
        {
            if (this.iat_addr == IntPtr.Zero)
            {
                this.LastError = "IAT is not initialized.";
                return IntPtr.Zero;
            }

            string key = dll_name + "$" + func_name;

            // do we already have it in our IAT table? If not lookup and add
            if (!this.iat_entries.ContainsKey(key))
            {
                object[] llParams = new object[] { dll_name };
                IntPtr dll_handle = Generic.InvokeFunc<IntPtr>(Resolver.GetFunc("ll"), typeof(LlDelegate), ref llParams);
                if (dll_handle == IntPtr.Zero)
                {
                    this.LastError = $"Unable to load library {dll_name}";
                    return IntPtr.Zero;
                }

                object[] gpaParams = new object[] { dll_handle, func_name };
                IntPtr func_ptr = Generic.InvokeFunc<IntPtr>(Resolver.GetFunc("gpa"), typeof(GPADelegate), ref gpaParams);
                if (func_ptr == IntPtr.Zero)
                {
                    this.LastError = $"Unable to resolve {func_name} from {dll_name}";
                    return IntPtr.Zero;
                }

                return Add(dll_name, func_name, func_ptr);
            }

            return this.iat_entries[key];
        }

        // This can also be called directly for functions where you already know the address (e.g. helper functions)
        public IntPtr Add(string dll_name, string func_name, IntPtr func_address)
        {
            if (this.iat_addr == IntPtr.Zero)
            {
                this.LastError = "IAT is not initialized.";
                return IntPtr.Zero;
            }

            // check we have space in our IAT table
            if ((this.iat_count + 1) * IntPtr.Size > (this.iat_pages * Environment.SystemPageSize))
            {
                this.LastError = "Run out of space for IAT entries!";
                return IntPtr.Zero;
            }

            string key = dll_name + "$" + func_name;
            IntPtr entryAddr = this.iat_addr + (this.iat_count * IntPtr.Size);
            Marshal.WriteInt64(entryAddr, func_address.ToInt64());
            this.iat_entries[key] = entryAddr;
            this.iat_count++;
            return entryAddr;
        }

        public bool Update(string dll_name, string func_name, IntPtr func_address, out string error)
        {
            string key = dll_name + "$" + func_name;
            if (!this.iat_entries.TryGetValue(key, out IntPtr entryAddr))
            {
                error = $"Unable to update IAT entry for {key} as don't have an existing entry for it";
                this.LastError = error;
                return false;
            }

            // Write the new address into our IAT memory.
            // we don't need to update our internal iat_entries dict as that is just a mapping of name to IAT memory location.
            Marshal.WriteInt64(entryAddr, func_address.ToInt64());
            error = string.Empty;
            return true;
        }

        internal void Clear()
        {
            if (this.iat_addr == IntPtr.Zero)
            {
                return;
            }

            // zero out memory
            NativeDeclarations.ZeroMemory(this.iat_addr, this.iat_pages * Environment.SystemPageSize);

            // free it
            object[] vfParams = new object[] { this.iat_addr, (uint)0, NativeDeclarations.MEM_RELEASE };
            Generic.InvokeFunc<bool>(Resolver.GetFunc("vf"), typeof(VfDelegate), ref vfParams);
            this.iat_addr = IntPtr.Zero;
        }
    }
}
