using System.Runtime.InteropServices;
using System;

namespace NidhoggCSharpApi
{
    internal partial class NidhoggApi
    {
        private const uint METHOD_BUFFERED = 0;
        private const uint FILE_ANY_ACCESS = 0;

        private uint IOCTL_PROTECT_UNPROTECT_PROCESS = CTL_CODE(0x8000, 0x800, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_CLEAR_PROCESS_PROTECTION = CTL_CODE(0x8000, 0x801, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_HIDE_UNHIDE_PROCESS = CTL_CODE(0x8000, 0x802, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_ELEVATE_PROCESS = CTL_CODE(0x8000, 0x803, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_SET_PROCESS_SIGNATURE_LEVEL = CTL_CODE(0x8000, 0x804, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_QUERY_PROTECTED_PROCESSES = CTL_CODE(0x8000, 0x805, METHOD_BUFFERED, FILE_ANY_ACCESS);

        private uint IOCTL_PROTECT_UNPROTECT_THREAD = CTL_CODE(0x8000, 0x806, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_CLEAR_THREAD_PROTECTION = CTL_CODE(0x8000, 0x807, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_HIDE_UNHIDE_THREAD = CTL_CODE(0x8000, 0x808, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_QUERY_PROTECTED_THREADS = CTL_CODE(0x8000, 0x809, METHOD_BUFFERED, FILE_ANY_ACCESS);

        private uint IOCTL_PROTECT_UNPROTECT_FILE = CTL_CODE(0x8000, 0x80A, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_CLEAR_FILE_PROTECTION = CTL_CODE(0x8000, 0x80B, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_QUERY_FILES = CTL_CODE(0x8000, 0x80C, METHOD_BUFFERED, FILE_ANY_ACCESS);

        private uint IOCTL_PROTECT_REGITEM = CTL_CODE(0x8000, 0x80D, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_UNPROTECT_REGITEM = CTL_CODE(0x8000, 0x80E, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_CLEAR_REGITEMS = CTL_CODE(0x8000, 0x80F, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_QUERY_REGITEMS = CTL_CODE(0x8000, 0x810, METHOD_BUFFERED, FILE_ANY_ACCESS);

        private uint IOCTL_PATCH_MODULE = CTL_CODE(0x8000, 0x811, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_INJECT_SHELLCODE = CTL_CODE(0x8000, 0x812, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_INJECT_DLL = CTL_CODE(0x8000, 0x813, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_HIDE_MODULE = CTL_CODE(0x8000, 0x814, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_HIDE_UNHIDE_DRIVER = CTL_CODE(0x8000, 0x815, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_DUMP_CREDENTIALS = CTL_CODE(0x8000, 0x816, METHOD_BUFFERED, FILE_ANY_ACCESS);

        private uint IOCTL_LIST_OBCALLBACKS = CTL_CODE(0x8000, 0x817, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_LIST_PSROUTINES = CTL_CODE(0x8000, 0x818, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_LIST_REGCALLBACKS = CTL_CODE(0x8000, 0x819, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_REMOVE_RESTORE_CALLBACK = CTL_CODE(0x8000, 0x81A, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_ENABLE_DISABLE_ETWTI = CTL_CODE(0x8000, 0x81B, METHOD_BUFFERED, FILE_ANY_ACCESS);

        private uint IOCTL_HIDE_UNHIDE_PORT = CTL_CODE(0x8000, 0x81C, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_CLEAR_HIDDEN_PORTS = CTL_CODE(0x8000, 0x81D, METHOD_BUFFERED, FILE_ANY_ACCESS);
        private uint IOCTL_QUERY_HIDDEN_PORTS = CTL_CODE(0x8000, 0x81E, METHOD_BUFFERED, FILE_ANY_ACCESS);

        private uint IOCTL_EXEC_SCRIPT = CTL_CODE(0x8000, 0x81F, METHOD_BUFFERED, FILE_ANY_ACCESS);

        private static uint CTL_CODE(uint DeviceType, uint Function, uint Method, uint Access)
        {
            return ((DeviceType) << 16) | ((Access) << 14) | ((Function) << 2) | (Method);
        }

        private NidhoggErrorCodes NidhoggSendDataIoctl<DataType>(DataType data, uint ioctl)
        {
            if (!IsConnected)
            {
                lastError = NidhoggErrorCodes.NIDHOGG_ERROR_CONNECT_DRIVER;
                LastErrorMessage = "Not connected to Nidhogg driver.";
                return lastError;
            }

            IntPtr dataPtr = IntPtr.Zero;
            NidhoggErrorCodes errorCode = NidhoggErrorCodes.NIDHOGG_SUCCESS;

            try
            {
                int size = Marshal.SizeOf<DataType>();
                dataPtr = Marshal.AllocHGlobal(size);
                Marshal.StructureToPtr(data, dataPtr, false);

                if (!DeviceIoControl(hNidhogg, ioctl, dataPtr,
                        (uint)size, IntPtr.Zero, 0, out uint _, IntPtr.Zero))
                {
                    errorCode = NidhoggErrorCodes.NIDHOGG_ERROR_DEVICECONTROL_DRIVER;
                    LastErrorMessage = "Failed to execute DeviceIoControl";
                }
            }
            catch (OutOfMemoryException)
            {
                errorCode = NidhoggErrorCodes.NIDHOGG_GENERAL_ERROR;
                LastErrorMessage = "Out of memory";
            }
            finally
            {
                if (dataPtr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(dataPtr);
                }
            }

            lastError = errorCode;
            return errorCode;
        }

        private bool TryNidhoggRecieveDataIoctl<DataType>(DataType data, uint ioctl, out DataType returnedData)
        {
            returnedData = default;
            if (!IsConnected)
            {
                lastError = NidhoggErrorCodes.NIDHOGG_ERROR_CONNECT_DRIVER;
                LastErrorMessage = "Not connected to Nidhogg driver.";
                return false;
            }

            IntPtr dataPtr = IntPtr.Zero;
            try
            {
                int size = Marshal.SizeOf<DataType>();
                dataPtr = Marshal.AllocHGlobal(size);
                Marshal.StructureToPtr(data, dataPtr, false);

                if (!DeviceIoControl(hNidhogg, ioctl, IntPtr.Zero, 0, dataPtr,
                    (uint)size, out uint _, IntPtr.Zero))
                {
                    lastError = NidhoggErrorCodes.NIDHOGG_ERROR_DEVICECONTROL_DRIVER;
                    LastErrorMessage = "Failed to execute DeviceIoControl";
                    return false;
                }

                returnedData = Marshal.PtrToStructure<DataType>(dataPtr);
                lastError = NidhoggErrorCodes.NIDHOGG_SUCCESS;
                return true;
            }
            catch (OutOfMemoryException)
            {
                lastError = NidhoggErrorCodes.NIDHOGG_GENERAL_ERROR;
                LastErrorMessage = "Out of memory";
                return false;
            }
            finally
            {
                if (dataPtr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(dataPtr);
                }
            }
        }

        private DataType NidhoggRecieveDataIoctl<DataType>(DataType data, uint ioctl)
        {
            return TryNidhoggRecieveDataIoctl(data, ioctl, out DataType returnedData) ? returnedData : default;
        }

        private bool TryNidhoggSendRecieveDataIoctl<DataType>(DataType data, uint ioctl, out DataType returnedData)
        {
            returnedData = default;
            if (!IsConnected)
            {
                lastError = NidhoggErrorCodes.NIDHOGG_ERROR_CONNECT_DRIVER;
                LastErrorMessage = "Not connected to Nidhogg driver.";
                return false;
            }

            IntPtr dataPtr = IntPtr.Zero;
            try
            {
                int size = Marshal.SizeOf<DataType>();
                dataPtr = Marshal.AllocHGlobal(size);
                Marshal.StructureToPtr(data, dataPtr, false);

                if (!DeviceIoControl(hNidhogg, ioctl, dataPtr, (uint)size, dataPtr,
                    (uint)size, out uint _, IntPtr.Zero))
                {
                    lastError = NidhoggErrorCodes.NIDHOGG_ERROR_DEVICECONTROL_DRIVER;
                    LastErrorMessage = "Failed to execute DeviceIoControl";
                    return false;
                }

                returnedData = Marshal.PtrToStructure<DataType>(dataPtr);
                lastError = NidhoggErrorCodes.NIDHOGG_SUCCESS;
                return true;
            }
            catch (OutOfMemoryException)
            {
                lastError = NidhoggErrorCodes.NIDHOGG_GENERAL_ERROR;
                LastErrorMessage = "Out of memory";
                return false;
            }
            finally
            {
                if (dataPtr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(dataPtr);
                }
            }
        }

        private DataType NidhoggSendRecieveDataIoctl<DataType>(DataType data, uint ioctl)
        {
            return TryNidhoggSendRecieveDataIoctl(data, ioctl, out DataType returnedData) ? returnedData : default;
        }
    }
}