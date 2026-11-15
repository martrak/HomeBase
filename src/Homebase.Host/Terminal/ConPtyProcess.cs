using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Homebase.Host.Terminal;

/// <summary>
/// Thin P/Invoke wrapper around the Windows ConPTY API (CreatePseudoConsole and friends).
/// Spawns a process attached to a pseudo-console instead of a real console window, so its
/// VT100 output can be captured and rendered by an in-app terminal emulator (xterm.js).
/// </summary>
public sealed class ConPtyProcess : IDisposable
{
    public event Action<byte[]>? OutputReceived;
    public event EventHandler? Exited;

    private IntPtr _hPc = IntPtr.Zero;
    private SafeFileHandle? _inputWrite;
    private SafeFileHandle? _outputRead;
    private FileStream? _inputStream;
    private PROCESS_INFORMATION _processInfo;
    private IntPtr _attributeList = IntPtr.Zero;
    private Thread? _readThread;
    private volatile bool _disposed;

    public void Start(string commandLine, string workingDirectory, short cols, short rows)
    {
        if (!CreatePipe(out var inputReadSide, out var inputWriteSide, IntPtr.Zero, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!CreatePipe(out var outputReadSide, out var outputWriteSide, IntPtr.Zero, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        _inputWrite = inputWriteSide;
        _outputRead = outputReadSide;
        _inputStream = new FileStream(_inputWrite, FileAccess.Write);

        var size = new COORD { X = cols, Y = rows };
        var hr = CreatePseudoConsole(size, inputReadSide, outputWriteSide, 0, out _hPc);
        // ConPTY duplicates the handles it needs; our copies of its ends must be closed.
        inputReadSide.Dispose();
        outputWriteSide.Dispose();
        if (hr != 0) throw new InvalidOperationException($"CreatePseudoConsole failed: 0x{hr:X8}");

        var startupInfo = BuildStartupInfo(_hPc);

        var processSecurity = new SECURITY_ATTRIBUTES();
        var threadSecurity = new SECURITY_ATTRIBUTES();
        var commandLineBuffer = commandLine + "\0";

        var created = CreateProcess(
            null,
            commandLineBuffer,
            ref processSecurity,
            ref threadSecurity,
            false,
            EXTENDED_STARTUPINFO_PRESENT,
            IntPtr.Zero,
            workingDirectory,
            ref startupInfo,
            out _processInfo);

        DeleteProcThreadAttributeList(_attributeList);
        Marshal.FreeHGlobal(_attributeList);
        _attributeList = IntPtr.Zero;

        if (!created) throw new Win32Exception(Marshal.GetLastWin32Error());

        _readThread = new Thread(ReadLoop) { IsBackground = true };
        _readThread.Start();

        ThreadPool.RegisterWaitForSingleObject(
            new AutoResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(_processInfo.hProcess, ownsHandle: false) },
            (_, _) => Exited?.Invoke(this, EventArgs.Empty),
            null,
            Timeout.Infinite,
            executeOnlyOnce: true);
    }

    public void Resize(short cols, short rows)
    {
        if (_hPc == IntPtr.Zero) return;
        ResizePseudoConsole(_hPc, new COORD { X = cols, Y = rows });
    }

    private readonly object _inputLock = new();

    public void WriteInput(string text)
    {
        if (_inputStream is null || _disposed) return;
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        // Input can arrive concurrently from several browser tabs.
        lock (_inputLock)
        {
            _inputStream.Write(bytes, 0, bytes.Length);
            _inputStream.Flush();
        }
    }

    private void ReadLoop()
    {
        if (_outputRead is null) return;
        using var stream = new FileStream(_outputRead, FileAccess.Read);
        var buffer = new byte[4096];
        try
        {
            int read;
            while (!_disposed && (read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                var chunk = new byte[read];
                Array.Copy(buffer, chunk, read);
                OutputReceived?.Invoke(chunk);
            }
        }
        catch (IOException)
        {
            // Pipe closed — process exited or Dispose ran.
        }
    }

    private static STARTUPINFOEX BuildStartupInfo(IntPtr hPc)
    {
        var size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);

        var startupInfo = new STARTUPINFOEX();
        startupInfo.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
        // The host runs as a console app. Without this the child inherits our console's std handles and
        // writes there instead of to the pseudo-console. Null handles make it use the pseudo-console.
        startupInfo.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
        startupInfo.lpAttributeList = Marshal.AllocHGlobal(size);

        if (!InitializeProcThreadAttributeList(startupInfo.lpAttributeList, 1, 0, ref size))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        if (!UpdateProcThreadAttribute(
                startupInfo.lpAttributeList,
                0,
                (IntPtr)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                hPc,
                (IntPtr)IntPtr.Size,
                IntPtr.Zero,
                IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return startupInfo;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_hPc != IntPtr.Zero)
        {
            ClosePseudoConsole(_hPc);
            _hPc = IntPtr.Zero;
        }

        _inputStream?.Dispose();
        _outputRead?.Dispose();

        if (_processInfo.hProcess != IntPtr.Zero)
        {
            CloseHandle(_processInfo.hProcess);
            CloseHandle(_processInfo.hThread);
        }

        if (_attributeList != IntPtr.Zero)
        {
            DeleteProcThreadAttributeList(_attributeList);
            Marshal.FreeHGlobal(_attributeList);
        }
    }

    // --- P/Invoke plumbing ---

    private const int PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const int STARTF_USESTDHANDLES = 0x00000100;

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, IntPtr lpPipeAttributes, int nSize);

    [DllImport("kernel32.dll")]
    private static extern int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("kernel32.dll")]
    private static extern void ResizePseudoConsole(IntPtr hPC, COORD size);

    [DllImport("kernel32.dll")]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(
        string? lpApplicationName,
        string lpCommandLine,
        ref SECURITY_ATTRIBUTES lpProcessAttributes,
        ref SECURITY_ATTRIBUTES lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string lpCurrentDirectory,
        ref STARTUPINFOEX lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
