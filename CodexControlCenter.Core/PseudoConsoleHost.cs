using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace CodexControlCenter.Core;

public sealed class PseudoConsoleHost : IDisposable
{
    private const int StartUseStandardHandles = 0x00000100;

    private IntPtr console;
    private FileStream? input, output;
    private Process? process;
    private readonly Channel<byte[]> writes = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.Wait
    });
    private int stopped;
    public event Action<string>? Output;
    public event Action<int?>? Ended;

    [StructLayout(LayoutKind.Sequential)]
    private struct Coord { public short X, Y; public Coord(short x, short y) { X = x; Y = y; } }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public IntPtr reserved, desktop, title;
        public int x, y, xSize, ySize, xChars, yChars, fill, flags;
        public short show, reservedSize;
        public IntPtr reservedBytes, stdin, stdout, stderr;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo info; public IntPtr attributes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public IntPtr process, thread; public int processId, threadId; }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CreatePipe(out IntPtr read, out IntPtr write, IntPtr security, int size);
    [DllImport("kernel32.dll")] private static extern int CreatePseudoConsole(Coord size, IntPtr input, IntPtr output, uint flags, out IntPtr console);
    [DllImport("kernel32.dll")] private static extern int ResizePseudoConsole(IntPtr console, Coord size);
    [DllImport("kernel32.dll")] private static extern void ClosePseudoConsole(IntPtr console);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes,
        bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInfo info);

    public const string WindowsPowerShellOptions = "-NoLogo -NoProfile";

    // A parent pwsh process can prepend its own edition-specific PSReadLine.
    // Only remove directories belonging to pwsh, and only for the Windows PowerShell child.
    private static IntPtr WindowsShellEnvironment(string executable)
    {
        if (!Path.GetFileName(executable).Equals("powershell.exe", StringComparison.OrdinalIgnoreCase))
            return IntPtr.Zero;
        var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(x => (string)x.Key, x => (string)x.Value!, StringComparer.OrdinalIgnoreCase);
        if (!environment.TryGetValue("PSModulePath", out var paths)) return IntPtr.Zero;
        var filtered = string.Join(';', paths.Split(';').Where(path =>
            !path.EndsWith(@"\Modules", StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            !File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "pwsh.exe"))));
        if (filtered == paths) return IntPtr.Zero;
        environment["PSModulePath"] = filtered;
        var block = string.Join('\0', environment.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Key + "=" + x.Value)) + '\0';
        return Marshal.StringToHGlobalUni(block);
    }

    public void Start(string executable, string directory, int cols, int rows, string shellOptions = "")
    {
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException(directory);
        IntPtr inRead = IntPtr.Zero, inWrite = IntPtr.Zero, outRead = IntPtr.Zero, outWrite = IntPtr.Zero;
        IntPtr list = IntPtr.Zero, environment = IntPtr.Zero;
        bool initialized = false;
        try
        {
            if (!CreatePipe(out inRead, out inWrite, IntPtr.Zero, 0) ||
                !CreatePipe(out outRead, out outWrite, IntPtr.Zero, 0)) throw new Win32Exception();
            Marshal.ThrowExceptionForHR(CreatePseudoConsole(Size(cols, rows), inRead, outWrite, 0, out console));
            IntPtr size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            list = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size)) throw new Win32Exception();
            initialized = true;
            if (!UpdateProcThreadAttribute(list, 0, (IntPtr)0x00020016, console, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception();
            var startup = new StartupInfoEx
            {
                // Null standard handles let Windows attach its ConPTY handles even when ours are redirected.
                info = new StartupInfo { cb = Marshal.SizeOf<StartupInfoEx>(), flags = StartUseStandardHandles },
                attributes = list
            };
            environment = WindowsShellEnvironment(executable);
            if (!CreateProcessW(null, new StringBuilder($"\"{executable}\" {shellOptions}"), IntPtr.Zero, IntPtr.Zero,
                    false, 0x00080000 | 0x00000400, environment, directory, ref startup, out var child))
                throw new Win32Exception();
            try { process = Process.GetProcessById(child.processId); }
            finally { CloseHandle(child.thread); CloseHandle(child.process); }
            input = new FileStream(new SafeFileHandle(inWrite, true), FileAccess.Write, bufferSize: 1);
            inWrite = IntPtr.Zero;
            output = new FileStream(new SafeFileHandle(outRead, true), FileAccess.Read, bufferSize: 1);
            outRead = IntPtr.Zero;
            _ = Task.Factory.StartNew(ReadOutput, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _ = Task.Factory.StartNew(WriteInput, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _ = Task.Run(async () =>
            {
                int? exitCode = null;
                try { await process.WaitForExitAsync(); exitCode = process.ExitCode; }
                catch (InvalidOperationException) { }
                Ended?.Invoke(exitCode);
            });
        }
        catch
        {
            if (inRead != IntPtr.Zero) { CloseHandle(inRead); inRead = IntPtr.Zero; }
            if (outWrite != IntPtr.Zero) { CloseHandle(outWrite); outWrite = IntPtr.Zero; }
            if (outRead != IntPtr.Zero) { CloseHandle(outRead); outRead = IntPtr.Zero; }
            Dispose();
            throw;
        }
        finally
        {
            if (environment != IntPtr.Zero) Marshal.FreeHGlobal(environment);
            if (initialized) DeleteProcThreadAttributeList(list);
            if (list != IntPtr.Zero) Marshal.FreeHGlobal(list);
            foreach (var handle in new[] { inRead, inWrite, outRead, outWrite })
                if (handle != IntPtr.Zero) CloseHandle(handle);
        }
    }

    private static Coord Size(int cols, int rows) => new((short)Math.Clamp(cols, 1, 500), (short)Math.Clamp(rows, 1, 300));
    public void Resize(int cols, int rows)
    {
        lock (this)
            if (console != IntPtr.Zero) ResizePseudoConsole(console, Size(cols, rows));
    }
    public bool Send(string text) => text.Length <= 65536 && writes.Writer.TryWrite(Encoding.UTF8.GetBytes(text));
    private void WriteInput()
    {
        try
        {
            while (writes.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                while (writes.Reader.TryRead(out var bytes)) { input!.Write(bytes); input.Flush(); }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }
    private void ReadOutput()
    {
        try
        {
            var decoder = Encoding.UTF8.GetDecoder();
            var bytes = new byte[4096];
            var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            int count;
            while ((count = output!.Read(bytes)) > 0)
            {
                var length = decoder.GetChars(bytes.AsSpan(0, count), chars, flush: false);
                if (length > 0) Output?.Invoke(new string(chars, 0, length));
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        writes.Writer.TryComplete();
        try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch { }
        input?.Dispose();
        lock (this)
        {
            if (console != IntPtr.Zero) { ClosePseudoConsole(console); console = IntPtr.Zero; }
        }
        output?.Dispose();
        process?.Dispose();
    }
}
