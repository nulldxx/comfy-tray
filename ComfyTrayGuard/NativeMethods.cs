using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ComfyTray;

/// <summary>
/// The Win32 calls the guard cannot reach from managed code.
///
/// <para>
/// <c>[LibraryImport]</c> rather than <c>[DllImport]</c>, because the repository builds with
/// <c>TreatWarningsAsErrors</c> and <c>AnalysisLevel=latest-All</c>, under which SYSLIB1054
/// makes the older attribute an error.
/// </para>
/// </summary>
internal static partial class NativeMethods
{
    /// <summary>
    /// Identifies the process at the other end of a connected pipe. Used only to record who
    /// connected — see <see cref="PipeServer"/> for why that is an audit trail rather than a
    /// security control.
    /// </summary>
    public static bool TryGetClientProcessId(SafePipeHandle handle, out uint clientProcessId)
    {
        clientProcessId = 0;

        // The source-generated marshaller cannot take a SafeHandle (SYSLIB1051), so the raw
        // handle is passed instead. Ref-counting it around the call is what a SafeHandle would
        // otherwise be doing: without it the pipe could be closed on another thread mid-call and
        // the handle reused for something else.
        var referenced = false;
        try
        {
            handle.DangerousAddRef(ref referenced);
            return GetNamedPipeClientProcessId(handle.DangerousGetHandle(), out clientProcessId);
        }
        finally
        {
            if (referenced)
            {
                handle.DangerousRelease();
            }
        }
    }

    /// <summary>
    /// Sets a service's recovery actions: restart it <paramref name="restarts"/> times, each after
    /// <paramref name="restartDelay"/>, then do nothing. The failure count clears after
    /// <paramref name="resetPeriod"/> without a failure.
    ///
    /// <para>
    /// The trailing "none" is what makes this a limit. The SCM repeats the last action in the list
    /// for every failure past its end, so a list of restarts alone restarts forever.
    /// </para>
    /// </summary>
    /// <exception cref="System.ComponentModel.Win32Exception">The SCM refused.</exception>
    public static unsafe void SetRestartLimit(
        string serviceName, int restarts, TimeSpan restartDelay, TimeSpan resetPeriod)
    {
        ArgumentException.ThrowIfNullOrEmpty(serviceName);
        ArgumentOutOfRangeException.ThrowIfNegative(restarts);

        var actions = new ScAction[restarts + 1];
        for (var i = 0; i < restarts; i++)
        {
            actions[i] = new ScAction { Type = ScActionRestart, Delay = (uint)restartDelay.TotalMilliseconds };
        }

        actions[restarts] = new ScAction { Type = ScActionNone, Delay = 0 };

        var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager == 0)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        }

        try
        {
            // SERVICE_START as well as SERVICE_CHANGE_CONFIG: the SCM requires it before it will
            // accept a restart action.
            var service = OpenServiceW(manager, serviceName, ServiceChangeConfig | ServiceStart);
            if (service == 0)
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            }

            try
            {
                fixed (ScAction* first = actions)
                {
                    // Null reboot message and command mean "leave unchanged".
                    var config = new ServiceFailureActions
                    {
                        ResetPeriod = (uint)resetPeriod.TotalSeconds,
                        RebootMessage = 0,
                        Command = 0,
                        ActionCount = (uint)actions.Length,
                        Actions = first,
                    };

                    if (!ChangeServiceConfig2W(service, ServiceConfigFailureActions, &config))
                    {
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
                    }
                }
            }
            finally
            {
                _ = CloseServiceHandle(service);
            }
        }
        finally
        {
            _ = CloseServiceHandle(manager);
        }
    }

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceChangeConfig = 0x0002;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceConfigFailureActions = 2;
    private const int ScActionNone = 0;
    private const int ScActionRestart = 1;

    /// <summary><c>SC_ACTION</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ScAction
    {
        public int Type;
        public uint Delay;
    }

    /// <summary><c>SERVICE_FAILURE_ACTIONSW</c>. Blittable, so it crosses as a plain pointer.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ServiceFailureActions
    {
        public uint ResetPeriod;
        public nint RebootMessage;
        public nint Command;
        public uint ActionCount;
        public ScAction* Actions;
    }

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint OpenServiceW(nint manager, string serviceName, uint desiredAccess);

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool ChangeServiceConfig2W(nint service, uint infoLevel, void* info);

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(nint handle);

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(nint pipe, out uint clientProcessId);
}
