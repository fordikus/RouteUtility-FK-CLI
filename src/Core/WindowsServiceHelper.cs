using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretFK.Cli.Core;

/// <summary>
/// Registers, updates, and starts Windows services directly through advapi32.dll
/// to avoid sc.exe command-line length and quote-escaping limits.
/// </summary>
internal static class WindowsServiceHelper
{
    private const uint ScManagerAllAccess = 0xF003F;
    private const uint ServiceAllAccess = 0xF01FF;
    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceAutoStart = 0x00000002;
    private const uint ServiceDemandStart = 0x00000003;
    private const uint ServiceNoChange = 0xFFFFFFFF;
    private const uint ServiceErrorNormal = 0x00000001;
    private const int ErrorServiceAlreadyRunning = 1056;

    private const uint ServiceStartPending = 0x00000002;
    private const uint ServiceStopPending = 0x00000003;
    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceRunning = 0x00000004;
    private const uint ServiceAcceptStop = 0x00000001;
    private const uint ServiceAcceptShutdown = 0x00000004;
    private const uint ServiceControlStop = 0x00000001;
    private const uint ServiceControlShutdown = 0x00000005;

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceTableEntry
    {
        public IntPtr lpServiceName;
        public IntPtr lpServiceProc;
    }

    private delegate void ServiceMainCallback(uint dwArgc, IntPtr lpszArgv);
    private delegate void ServiceCtrlHandlerCallback(uint dwControl);

    public static (bool Ok, string Error) InstallOrUpdateAndStart(
        string serviceName,
        string displayName,
        string binaryPathWithArgs,
        bool autoStart)
        => InstallOrUpdateService(serviceName, displayName, binaryPathWithArgs, autoStart, startNow: true);

    public static (bool Ok, string Error) EnsureRegistered(
        string serviceName,
        string displayName,
        string binaryPathWithArgs,
        bool autoStart)
        => InstallOrUpdateService(serviceName, displayName, binaryPathWithArgs, autoStart, startNow: false);

    private static (bool Ok, string Error) InstallOrUpdateService(
        string serviceName,
        string displayName,
        string binaryPathWithArgs,
        bool autoStart,
        bool startNow)
    {
        IntPtr scm = OpenSCManagerW(null, null, ScManagerAllAccess);
        if (scm == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return (false, $"OpenSCManager failed ({err}): {new Win32Exception(err).Message}");
        }

        try
        {
            uint startType = autoStart ? ServiceAutoStart : ServiceDemandStart;
            IntPtr svc = OpenServiceW(scm, serviceName, ServiceAllAccess);

            if (svc != IntPtr.Zero)
            {
                if (!ChangeServiceConfigW(
                    svc,
                    ServiceWin32OwnProcess,
                    startType,
                    ServiceErrorNormal,
                    binaryPathWithArgs,
                    null,
                    IntPtr.Zero,
                    null,
                    null,
                    null,
                    displayName))
                {
                    int err = Marshal.GetLastWin32Error();
                    CloseServiceHandle(svc);
                    return (false, $"ChangeServiceConfig failed ({err}): {new Win32Exception(err).Message}");
                }
            }
            else
            {
                svc = CreateServiceW(
                    scm,
                    serviceName,
                    displayName,
                    ServiceAllAccess,
                    ServiceWin32OwnProcess,
                    startType,
                    ServiceErrorNormal,
                    binaryPathWithArgs,
                    null,
                    IntPtr.Zero,
                    null,
                    null,
                    null);

                if (svc == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    return (false, $"CreateService failed ({err}): {new Win32Exception(err).Message}");
                }
            }

            try
            {
                if (startNow && !StartServiceW(svc, 0, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != ErrorServiceAlreadyRunning)
                    {
                        return (false, $"StartService failed ({err}): {new Win32Exception(err).Message}");
                    }
                }

                return (true, string.Empty);
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static (bool Ok, string Error) SetServiceAutoStart(string serviceName, bool autoStart)
    {
        IntPtr scm = OpenSCManagerW(null, null, ScManagerAllAccess);
        if (scm == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return (false, $"OpenSCManager failed ({err}): {new Win32Exception(err).Message}");
        }

        try
        {
            IntPtr service = OpenServiceW(scm, serviceName, ServiceAllAccess);
            if (service == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                return (false, $"OpenService failed ({err}): {new Win32Exception(err).Message}");
            }

            try
            {
                uint startType = autoStart ? ServiceAutoStart : ServiceDemandStart;
                if (!ChangeServiceConfigW(
                        service,
                        ServiceNoChange,
                        startType,
                        ServiceNoChange,
                        null,
                        null,
                        IntPtr.Zero,
                        null,
                        null,
                        null,
                        null))
                {
                    int err = Marshal.GetLastWin32Error();
                    return (false, $"ChangeServiceConfig failed ({err}): {new Win32Exception(err).Message}");
                }

                return (true, string.Empty);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    /// <summary>
    /// Runs an in-process Windows service host via SCM dispatcher without creating any window or tray icon.
    /// </summary>
    public static (bool Ok, string Error) RunWindowsService(
        string serviceName,
        Func<CancellationToken, Task> serviceMainAsync)
    {
        IntPtr statusHandle = IntPtr.Zero;
        using var cts = new CancellationTokenSource();
        ServiceCtrlHandlerCallback? ctrlHandler = null;

        void ReportState(uint state, uint acceptedControls, uint waitHintMs = 0, uint exitCode = 0)
        {
            if (statusHandle == IntPtr.Zero)
            {
                return;
            }

            var status = new ServiceStatus
            {
                dwServiceType = ServiceWin32OwnProcess,
                dwCurrentState = state,
                dwControlsAccepted = acceptedControls,
                dwWin32ExitCode = exitCode,
                dwServiceSpecificExitCode = 0,
                dwCheckPoint = 0,
                dwWaitHint = waitHintMs
            };
            SetServiceStatus(statusHandle, ref status);
        }

        ServiceMainCallback serviceMain = (_, _) =>
        {
            ctrlHandler = control =>
            {
                if (control is ServiceControlStop or ServiceControlShutdown)
                {
                    ReportState(ServiceStopPending, 0, waitHintMs: 10000);
                    try
                    {
                        cts.Cancel();
                    }
                    catch
                    {
                    }
                }
            };

            statusHandle = RegisterServiceCtrlHandlerW(serviceName, ctrlHandler);
            if (statusHandle == IntPtr.Zero)
            {
                return;
            }

            uint exitCode = 0;
            try
            {
                ReportState(ServiceStartPending, 0, waitHintMs: 5000);
                ReportState(ServiceRunning, ServiceAcceptStop | ServiceAcceptShutdown);
                serviceMainAsync(cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                exitCode = 1;
            }
            finally
            {
                ReportState(ServiceStopped, 0, exitCode: exitCode);
                GC.KeepAlive(ctrlHandler);
            }
        };

        IntPtr namePtr = Marshal.StringToHGlobalUni(serviceName);
        try
        {
            IntPtr mainPtr = Marshal.GetFunctionPointerForDelegate(serviceMain);
            var table = new ServiceTableEntry[]
            {
                new() { lpServiceName = namePtr, lpServiceProc = mainPtr },
                new() { lpServiceName = IntPtr.Zero, lpServiceProc = IntPtr.Zero }
            };

            bool ok = StartServiceCtrlDispatcherW(table);
            GC.KeepAlive(serviceMain);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                return (false, $"StartServiceCtrlDispatcherW failed ({err}): {new Win32Exception(err).Message}");
            }

            return (true, string.Empty);
        }
        finally
        {
            Marshal.FreeHGlobal(namePtr);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateServiceW(
        IntPtr hSCManager,
        string lpServiceName,
        string? lpDisplayName,
        uint dwDesiredAccess,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        string lpBinaryPathName,
        string? lpLoadOrderGroup,
        IntPtr lpdwTagId,
        string? lpDependencies,
        string? lpServiceStartName,
        string? lpPassword);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ChangeServiceConfigW(
        IntPtr hService,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        string? lpBinaryPathName,
        string? lpLoadOrderGroup,
        IntPtr lpdwTagId,
        string? lpDependencies,
        string? lpServiceStartName,
        string? lpPassword,
        string? lpDisplayName);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool StartServiceW(IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerW(string lpServiceName, ServiceCtrlHandlerCallback lpHandlerProc);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr hServiceStatus, ref ServiceStatus lpServiceStatus);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceCtrlDispatcherW([In] ServiceTableEntry[] lpServiceStartTable);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);
}
