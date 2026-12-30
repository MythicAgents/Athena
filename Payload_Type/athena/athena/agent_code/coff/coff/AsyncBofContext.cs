using System.Runtime.InteropServices;
using System.Text;
using Invoker.Dynamic;

namespace Agent
{
    /// <summary>
    /// Owns async BOF lifecycle primitives, thread-safe output buffering, and rooted native callbacks.
    /// </summary>
    internal sealed class AsyncBofContext : IDisposable
    {
        private const string InternalDllName = "RunOF";
        private const string BeaconWakeupSymbol = "BeaconWakeup";
        private const string BeaconGetStopJobEventSymbol = "BeaconGetStopJobEvent";
        private const string BeaconOutputSymbol = "BeaconOutput";
        private const string BeaconPrintfSymbol = "BeaconPrintf";
        private const int PrintfThunkPointerOffset = 0x20;
        private const int PrintfThunkAllocSize = 4096;

        // Saves r8/r9 into caller shadow space, passes va_list in r8, and calls managed handler with its own 40-byte frame.
        private static readonly byte[] PrintfThunkTemplate =
        {
            0x4C, 0x89, 0x44, 0x24, 0x18,       // mov [rsp+0x18], r8
            0x4C, 0x89, 0x4C, 0x24, 0x20,       // mov [rsp+0x20], r9
            0x4C, 0x8D, 0x44, 0x24, 0x18,       // lea r8, [rsp+0x18]
            0x48, 0x83, 0xEC, 0x28,             // sub rsp, 0x28
            0xFF, 0x15, 0x07, 0x00, 0x00, 0x00, // call qword ptr [rip+7]
            0x48, 0x83, 0xC4, 0x28,             // add rsp, 0x28
            0xC3,                               // ret
            0xCC, 0xCC,                         // int3 padding
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        };

        private readonly object _outputLock = new();
        private readonly StringBuilder _outputBuffer = new();
        private readonly Action? _onWakeup;

        // Rooted delegate instances kept alive until after the native thread terminates and Dispose runs.
        private readonly BeaconWakeupDelegate _wakeupDelegate;
        private readonly BeaconGetStopJobEventDelegate _getStopEventDelegate;
        private readonly BeaconOutputDelegate _outputDelegate;
        private readonly BeaconVPrintfDelegate _vprintfDelegate;

        private IntPtr _stopJobEvent;
        private IntPtr _printfThunkAddr;
        private bool _disposed;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void BeaconWakeupDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr BeaconGetStopJobEventDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void BeaconOutputDelegate(int type, IntPtr data, int len);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void BeaconVPrintfDelegate(int type, IntPtr fmt, IntPtr vaList);

        private delegate IntPtr VaDelegate(IntPtr lpStartAddr, uint size, uint flAllocationType, uint flProtect);
        private delegate bool VpDelegate(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);
        private delegate bool VfDelegate(IntPtr pAddress, uint size, uint freeType);
        private delegate bool ChDelegate(IntPtr hObject);

        public AsyncBofContext(Action? onWakeup)
        {
            _onWakeup = onWakeup;
            _wakeupDelegate = ManagedBeaconWakeup;
            _getStopEventDelegate = ManagedBeaconGetStopJobEvent;
            _outputDelegate = ManagedBeaconOutput;
            _vprintfDelegate = ManagedBeaconVPrintf;
            _stopJobEvent = NativeDeclarations.CreateEventW(IntPtr.Zero, bManualReset: true, bInitialState: false, lpName: null);
        }

        public bool TryRegisterAsyncApis(IAT iat, out string error)
        {
            ArgumentNullException.ThrowIfNull(iat);

            if (_stopJobEvent == IntPtr.Zero)
            {
                error = $"Failed to create stop job event (Win32 error: {Marshal.GetLastWin32Error()}).";
                return false;
            }

            IntPtr wakeupPtr = Marshal.GetFunctionPointerForDelegate(_wakeupDelegate);
            if (iat.Add(InternalDllName, BeaconWakeupSymbol, wakeupPtr) == IntPtr.Zero)
            {
                error = iat.LastError ?? $"Unable to register {BeaconWakeupSymbol} in IAT.";
                return false;
            }

            IntPtr stopEventPtr = Marshal.GetFunctionPointerForDelegate(_getStopEventDelegate);
            if (iat.Add(InternalDllName, BeaconGetStopJobEventSymbol, stopEventPtr) == IntPtr.Zero)
            {
                error = iat.LastError ?? $"Unable to register {BeaconGetStopJobEventSymbol} in IAT.";
                return false;
            }

            error = string.Empty;
            return true;
        }

        public bool TryEnableManagedOutput(IAT iat, out string error)
        {
            ArgumentNullException.ThrowIfNull(iat);

            if (!TryAllocatePrintfThunk(out error))
            {
                return false;
            }

            IntPtr outputPtr = Marshal.GetFunctionPointerForDelegate(_outputDelegate);
            if (!iat.Update(InternalDllName, BeaconOutputSymbol, outputPtr, out error))
            {
                return false;
            }

            return iat.Update(InternalDllName, BeaconPrintfSymbol, _printfThunkAddr, out error);
        }

        public void SignalStop()
        {
            IntPtr handle = Volatile.Read(ref _stopJobEvent);
            if (handle != IntPtr.Zero)
            {
                NativeDeclarations.SetEvent(handle);
            }
        }

        public string DrainOutput()
        {
            lock (_outputLock)
            {
                if (_outputBuffer.Length == 0)
                {
                    return string.Empty;
                }

                string text = _outputBuffer.ToString();
                _outputBuffer.Clear();
                return text;
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            ReleasePrintfThunk();
            CloseStopJobEvent();
        }

        private bool TryAllocatePrintfThunk(out string error)
        {
            object[] vaParams =
            {
                IntPtr.Zero,
                (uint)PrintfThunkAllocSize,
                NativeDeclarations.MEM_COMMIT | NativeDeclarations.MEM_RESERVE,
                NativeDeclarations.PAGE_READWRITE,
            };
            IntPtr addr = Generic.InvokeFunc<nint>(Resolver.GetFunc("va"), typeof(VaDelegate), ref vaParams);
            if (addr == IntPtr.Zero)
            {
                error = "VirtualAlloc failed for async BeaconPrintf thunk.";
                return false;
            }

            _printfThunkAddr = addr;
            Marshal.Copy(PrintfThunkTemplate, 0, addr, PrintfThunkTemplate.Length);
            IntPtr vprintfPtr = Marshal.GetFunctionPointerForDelegate(_vprintfDelegate);
            Marshal.WriteIntPtr(IntPtr.Add(addr, PrintfThunkPointerOffset), vprintfPtr);

            uint oldProtect = 0;
            object[] vpParams = { addr, (UIntPtr)PrintfThunkAllocSize, NativeDeclarations.PAGE_EXECUTE_READ, oldProtect };
            if (!Generic.InvokeFunc<bool>(Resolver.GetFunc("vp"), typeof(VpDelegate), ref vpParams))
            {
                error = "VirtualProtect failed for async BeaconPrintf thunk.";
                return false;
            }

            error = string.Empty;
            return true;
        }

        private void ReleasePrintfThunk()
        {
            if (_printfThunkAddr == IntPtr.Zero)
            {
                return;
            }

            uint oldProtect = 0;
            object[] vpParams = { _printfThunkAddr, (UIntPtr)PrintfThunkAllocSize, NativeDeclarations.PAGE_READWRITE, oldProtect };
            if (Generic.InvokeFunc<bool>(Resolver.GetFunc("vp"), typeof(VpDelegate), ref vpParams))
            {
                NativeDeclarations.ZeroMemory(_printfThunkAddr, PrintfThunkAllocSize);
            }

            object[] vfParams = { _printfThunkAddr, (uint)0, NativeDeclarations.MEM_RELEASE };
            Generic.InvokeFunc<bool>(Resolver.GetFunc("vf"), typeof(VfDelegate), ref vfParams);
            _printfThunkAddr = IntPtr.Zero;
        }

        private void CloseStopJobEvent()
        {
            IntPtr handle = Interlocked.Exchange(ref _stopJobEvent, IntPtr.Zero);
            if (handle == IntPtr.Zero)
            {
                return;
            }

            object[] chParams = { handle };
            Generic.InvokeFunc<bool>(Resolver.GetFunc("ch"), typeof(ChDelegate), ref chParams);
        }

        private void AppendOutput(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            lock (_outputLock)
            {
                _outputBuffer.Append(text);
            }
        }

        private void ManagedBeaconWakeup()
        {
            try
            {
                _onWakeup?.Invoke();
            }
            catch
            {
            }
        }

        private IntPtr ManagedBeaconGetStopJobEvent() => Volatile.Read(ref _stopJobEvent);

        private void ManagedBeaconOutput(int type, IntPtr data, int len)
        {
            try
            {
                if (data == IntPtr.Zero || len <= 0)
                {
                    return;
                }

                byte[] bytes = new byte[len];
                Marshal.Copy(data, bytes, 0, len);
                string text = Encoding.UTF8.GetString(bytes).Replace("\0", string.Empty, StringComparison.Ordinal);
                AppendOutput(text);
            }
            catch
            {
            }
        }

        private void ManagedBeaconVPrintf(int type, IntPtr fmt, IntPtr vaList)
        {
            try
            {
                if (fmt == IntPtr.Zero)
                {
                    return;
                }

                int len = NativeDeclarations._vscprintf(fmt, vaList);
                if (len <= 0)
                {
                    return;
                }

                byte[] buffer = new byte[len + 1];
                GCHandle handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                try
                {
                    int written = NativeDeclarations._vsnprintf(handle.AddrOfPinnedObject(), (nuint)buffer.Length, fmt, vaList);
                    if (written <= 0)
                    {
                        return;
                    }

                    int actualLen = Math.Min(written, len);
                    string text = Encoding.UTF8.GetString(buffer, 0, actualLen).Replace("\0", string.Empty, StringComparison.Ordinal);
                    if (!text.EndsWith('\n'))
                    {
                        text += "\n";
                    }

                    AppendOutput(text);
                }
                finally
                {
                    handle.Free();
                }
            }
            catch
            {
            }
        }
    }
}
