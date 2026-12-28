#define _AMD64
using Agent.Utilities;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Invoker.Dynamic;

namespace Agent
{
    class BofRunner : IDisposable
    {
        private const string BeaconFuncsResourceName = "coff.coff.beacon_funcs.x64.o";
        private const uint DefaultTimeoutSeconds = 60;
        private const uint MaxTimeoutSeconds = int.MaxValue / 1000;

        private Coff? beacon_helper;
        private Coff? bof;
        public IntPtr entry_point;
        private IAT? iat;
        private bool disposed;
        public Dictionary<string, string> parsed_args;

        private delegate uint WfsoDelegate(IntPtr hThread, int timeout);
        private delegate IntPtr CtDelegate(IntPtr lpThreadAttributes, uint dwStackSize, IntPtr lpStartAddres, IntPtr param, uint dwCreationFlags, IntPtr lpThreadId);
        private delegate bool gecDelegate(IntPtr hThread, out int lpExitcode);
        private delegate bool ChDelegate(IntPtr hObject);

        public BofRunner(Dictionary<string, string> parsed_args)
        {
            this.parsed_args = parsed_args ?? new Dictionary<string, string>();
        }

        public bool TryInit(out string error)
        {
            error = string.Empty;

            // first we need a basic IAT to hold function pointers
            // this needs to be done here so we can share it between our two object files
            this.iat = new IAT();
            if (!this.iat.IsInitialized)
            {
                error = this.iat.LastError ?? "Failed to initialize IAT.";
                return false;
            }

            // First init our beacon helper object file
            // This has the code for things like BeaconPrintf, BeaconOutput etc.
            // It also has a wrapper for the bof entry point (go_wrapper) that allows us to pass arguments.
            byte[] beacon_funcs;
            Assembly assembly = Assembly.GetExecutingAssembly();
            using Stream? resStream = assembly.GetManifestResourceStream(BeaconFuncsResourceName);
            if (resStream is null)
            {
                error = "Unable to load beacon_funcs resource";
                return false;
            }

            using (var ms = new MemoryStream())
            {
                resStream.CopyTo(ms);
                beacon_funcs = ms.ToArray();
            }

            if (!Coff.TryLoad(beacon_funcs, this.iat, out this.beacon_helper, out error))
            {
                return false;
            }

            byte[] serializedArgs;
            try
            {
                serializedArgs = this.parsed_args.TryGetValue("arguments", out string? rawArgs) && !string.IsNullOrEmpty(rawArgs)
                    ? Misc.Base64DecodeToByteArray(rawArgs)
                    : Array.Empty<byte>();
            }
            catch (Exception e)
            {
                error = $"Failed to decode BOF arguments: {e.Message}";
                return false;
            }

            // Serialise the arguments we want to send to our object file
            // Find our helper functions and entry wrapper (go_wrapper)
            if (!this.beacon_helper.TryResolveHelpers(serializedArgs, false, out this.entry_point, out error))
            {
                return false;
            }

            // this needs to be called after we've finished monkeying around with the BOF's memory
            if (!this.beacon_helper.SetPermissions(out error))
            {
                return false;
            }

            return true;
        }

        public bool TryLoadBof(out string error)
        {
            error = string.Empty;

            if (this.iat is null || !this.iat.IsInitialized)
            {
                error = "BofRunner is not initialized.";
                return false;
            }

            if (!this.parsed_args.TryGetValue("asm", out string? asmB64) || string.IsNullOrEmpty(asmB64))
            {
                error = "Missing required 'asm' argument.";
                return false;
            }

            if (!this.parsed_args.TryGetValue("functionName", out string? functionName) || string.IsNullOrEmpty(functionName))
            {
                error = "Missing required 'functionName' argument.";
                return false;
            }

            byte[] bofBytes;
            try
            {
                bofBytes = Misc.Base64DecodeToByteArray(asmB64);
            }
            catch (Exception e)
            {
                error = $"Failed to decode BOF bytes: {e.Message}";
                return false;
            }

            // create new coff
            if (!Coff.TryLoad(bofBytes, this.iat, out this.bof, out error))
            {
                return false;
            }

            // stitch up our go_wrapper and go functions
            if (!this.bof.StitchEntry(functionName, out error))
            {
                return false;
            }

            if (!this.bof.SetPermissions(out error))
            {
                return false;
            }

            return true;
        }

        public BofRunnerOutput RunBof(uint timeout)
        {
            StringBuilder debug_output = new StringBuilder();
            int exitCode = 0;
            IntPtr hThread = IntPtr.Zero;
            IntPtr hThreadToken = IntPtr.Zero;

            try
            {
                if (!NativeDeclarations.OpenThreadToken(
                        NativeDeclarations.GetCurrentThread(),
                        NativeDeclarations.TOKEN_IMPERSONATE,
                        true,
                        out hThreadToken))
                {
                    int tokenErr = Marshal.GetLastWin32Error();
                    if (tokenErr != NativeDeclarations.ERROR_NO_TOKEN)
                    {
                        return new BofRunnerOutput
                        {
                            Output = $"Failed to open current thread impersonation token (Win32 error: {tokenErr})",
                            ExitCode = -1
                        };
                    }
                    hThreadToken = IntPtr.Zero;
                }

                object[] ctParams = new object[] { IntPtr.Zero, (uint)0, this.entry_point, IntPtr.Zero, NativeDeclarations.CREATE_SUSPENDED, IntPtr.Zero };
                hThread = Generic.InvokeFunc<IntPtr>(Resolver.GetFunc("ct"), typeof(CtDelegate), ref ctParams);

                if (hThread == IntPtr.Zero)
                {
                    return new BofRunnerOutput
                    {
                        Output = $"Failed to create BOF thread (Win32 error: {Marshal.GetLastWin32Error()})",
                        ExitCode = -1
                    };
                }

                if (hThreadToken != IntPtr.Zero && !NativeDeclarations.SetThreadToken(ref hThread, hThreadToken))
                {
                    int setErr = Marshal.GetLastWin32Error();
                    NativeDeclarations.TerminateThread(hThread, 1);
                    return new BofRunnerOutput
                    {
                        Output = $"Failed to apply impersonation token to BOF thread (Win32 error: {setErr})",
                        ExitCode = -1
                    };
                }

                if (NativeDeclarations.ResumeThread(hThread) == unchecked((uint)-1))
                {
                    int resumeErr = Marshal.GetLastWin32Error();
                    NativeDeclarations.TerminateThread(hThread, 1);
                    return new BofRunnerOutput
                    {
                        Output = $"Failed to resume BOF thread (Win32 error: {resumeErr})",
                        ExitCode = -1
                    };
                }

                uint thread_timeout = timeout > 0 ? timeout : DefaultTimeoutSeconds;
                if (this.parsed_args.TryGetValue("timeout", out string? timeoutStr) && uint.TryParse(timeoutStr, out uint parsedTimeout) && parsedTimeout > 0)
                {
                    thread_timeout = parsedTimeout;
                }

                int timeoutMs = (int)(Math.Min(thread_timeout, MaxTimeoutSeconds) * 1000);
                object[] wfsoParams = new object[] { hThread, timeoutMs };
                uint resp = Generic.InvokeFunc<uint>(Resolver.GetFunc("wfso"), typeof(WfsoDelegate), ref wfsoParams);

                if (resp == (uint)NativeDeclarations.WaitEventEnum.WAIT_TIMEOUT)
                {
                    debug_output.AppendLine($"BOF timed out after {thread_timeout} seconds");
                }

                Console.Out.Flush();

                object[] gecParams = new object[] { hThread, exitCode };
                Generic.InvokeFunc<bool>(Resolver.GetFunc("gect"), typeof(gecDelegate), ref gecParams);

                exitCode = (int)gecParams[1];

                if (exitCode < 0)
                {
                    debug_output.AppendLine($"Exited with code: {exitCode}");
                }

                // try reading from our shared buffer
                // the buffer may have moved (e.g. if realloc'd) so we need to get its latest address
                if (this.beacon_helper != null && this.beacon_helper.global_buffer != IntPtr.Zero && this.beacon_helper.global_buffer_size_ptr != IntPtr.Zero)
                {
                    IntPtr output_addr = Marshal.ReadIntPtr(this.beacon_helper.global_buffer);
                    int output_size = Marshal.ReadInt32(this.beacon_helper.global_buffer_size_ptr);

                    if (output_addr != IntPtr.Zero && output_size > 0)
                    {
                        List<byte> output = new List<byte>();
                        int i = 0;
                        while (i < output_size)
                        {
                            byte c = Marshal.ReadByte(output_addr + i);
                            if (c == 0)
                            {
                                break;
                            }
                            output.Add(c);
                            i++;
                        }
                        debug_output.AppendLine(Encoding.ASCII.GetString(output.ToArray()));
                    }
                }

                return new BofRunnerOutput
                {
                    Output = debug_output.ToString(),
                    ExitCode = exitCode
                };
            }
            finally
            {
                if (hThreadToken != IntPtr.Zero)
                {
                    object[] chTokenParams = { hThreadToken };
                    Generic.InvokeFunc<bool>(Resolver.GetFunc("ch"), typeof(ChDelegate), ref chTokenParams);
                }

                if (hThread != IntPtr.Zero)
                {
                    object[] chParams = { hThread };
                    Generic.InvokeFunc<bool>(Resolver.GetFunc("ch"), typeof(ChDelegate), ref chParams);
                }

                // Clear the bof from memory
                ClearMemory();
            }
        }

        private void ClearMemory()
        {
            /* things that need cleaning up:
                - beacon_funcs BOF
                - the bof we ran
                - all of our input/output buffers
                - our IAT table
            */
            this.beacon_helper?.Dispose();
            this.bof?.Dispose();
            this.iat?.Clear();
        }

        public void Dispose()
        {
            if (this.disposed)
            {
                return;
            }
            this.disposed = true;
            ClearMemory();
        }
    }

    class BofRunnerOutput
    {
        internal string Output;
        internal int ExitCode;
    }
}