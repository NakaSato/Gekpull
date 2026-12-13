using System;
using System.IO;
using System.IO.Ports;
using System.Runtime.InteropServices;
using System.Text;

namespace Gekpull.Services;

/// <summary>
/// The application side of a serial pass-through (spec 14 CAP-3): the end of a virtual serial pair that Gekpull holds,
/// while the monitored application opens the other end. A pseudo-terminal created by Gekpull on macOS/Linux
/// (<see cref="PseudoTerminal"/>), or one port of a com0com pair on Windows (<see cref="SerialApplicationSide"/>).
/// Read and Write are called from different threads (one each); Dispose only once both have stopped.
/// </summary>
public interface IApplicationSide : IDisposable
{
    /// <summary>What the application opens: the pty's /dev/ttysNNN or /dev/pts/N, or (com0com) the name of Gekpull's end.</summary>
    string Path { get; }

    /// <summary>True when <see cref="Read"/> can tell whether the application has the other end open (a pty can; a COM port can't).</summary>
    bool CanTellConnection { get; }

    /// <summary>Waits up to <paramref name="timeoutMs"/> for bytes: the count read, 0 when none came, -1 when the application has the other end closed.</summary>
    int Read(byte[] buffer, int timeoutMs);

    /// <summary>Sends bytes to the application; false when they couldn't be delivered (nobody has the other end open).</summary>
    bool Write(byte[] data);

    /// <summary>Called when the application has just opened its end (only where <see cref="CanTellConnection"/>).</summary>
    void ApplicationOpened() { }
}

/// <summary>
/// A pseudo-terminal pair created with libc (macOS, Linux): Gekpull keeps the master end, the application opens
/// <see cref="Path"/> (the slave, <c>/dev/ttysNNN</c> on macOS, <c>/dev/pts/N</c> on Linux) as if it were a serial port.
///
/// The master is opened non-blocking and waited on with poll(), so Read returns within its timeout and Stop never hangs
/// in read(). The slave is put into raw mode once (no CR/LF translation, echo or ^C handling). Gekpull then closes its
/// own slave handle on purpose: with nobody holding the slave the master reports a hang-up (POLLHUP; read gives 0 on
/// macOS, EIO on Linux), which is how the document tells that the application has the port open or closed (MON-4).
/// While nobody has it open, Read returns -1 at once and the caller waits a little before asking again. Serial
/// libraries set the line mode themselves when they open a port; macOS also resets it when the last opener closes.
/// </summary>
public sealed class PseudoTerminal : IApplicationSide
{
    public static bool IsSupported => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    private static int ONoCtty => OperatingSystem.IsMacOS() ? 0x20000 : 0x100;
    private static int ONonBlock => OperatingSystem.IsMacOS() ? 0x4 : 0x800;
    private static int EAgain => OperatingSystem.IsMacOS() ? 35 : 11;
    /// <summary>Not inherited by child processes (e.g. the updater's restart), which would keep the port alive.</summary>
    private static int OCloExec => OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
    /// <summary>tcflush: discard what the master wrote that the slave hasn't read (the values differ per platform).</summary>
    private static int TcOFlush => OperatingSystem.IsMacOS() ? 2 : 1;
    private const int ORdWr = 2, EIntr = 4, EIo = 5;
    private const short PollIn = 1, PollOut = 4, PollErr = 8, PollHup = 0x10, PollNval = 0x20;

    private int _fd;

    public string Path { get; }
    public bool CanTellConnection => true;

    private PseudoTerminal(int fd, string path)
    {
        _fd = fd;
        Path = path;
    }

    /// <summary>Creates a new pair; <see cref="Path"/> is the end to give to the application.</summary>
    public static PseudoTerminal Create()
    {
        if (!IsSupported)
            throw new PlatformNotSupportedException("Gekpull creates virtual serial ports on macOS and Linux. On Windows, install com0com and enter the name of Gekpull's end of the pair.");
        int fd = Native.open("/dev/ptmx", ORdWr | ONoCtty | ONonBlock | OCloExec);
        if (fd < 0)
            throw Error("Can't create a virtual serial port (/dev/ptmx)");
        try
        {
            if (Native.grantpt(fd) != 0 || Native.unlockpt(fd) != 0)
                throw Error("Can't set up the virtual serial port");
            var name = new byte[256];
            int rc = Native.ptsname_r(fd, name, (nuint)name.Length);
            if (rc != 0)
                throw new IOException($"Can't get the virtual serial port's name (error {rc}).");
            int end = Array.IndexOf(name, (byte)0);
            string path = Encoding.UTF8.GetString(name, 0, end < 0 ? name.Length : end);
            MakeRaw(path);
            return new PseudoTerminal(fd, path);
        }
        catch
        {
            Native.close(fd);
            throw;
        }
    }

    /// <summary>Opens the slave once to put it in raw mode, then closes it (see the class remarks for why).</summary>
    private static void MakeRaw(string path)
    {
        int s = Native.open(path, ORdWr | ONoCtty | ONonBlock | OCloExec);
        if (s < 0)
            throw Error($"Can't open {path}");
        try
        {
            var termios = new byte[512]; // larger than struct termios on every platform; cfmakeraw edits it in place
            if (Native.tcgetattr(s, termios) != 0)
                throw Error($"Can't read the line settings of {path}");
            Native.cfmakeraw(termios);
            if (Native.tcsetattr(s, 0 /* TCSANOW */, termios) != 0)
                throw Error($"Can't set {path} to raw mode");
        }
        finally
        {
            Native.close(s);
        }
    }

    private static IOException Error(string what)
    {
        int errno = Marshal.GetLastPInvokeError();
        return new IOException($"{what}: {Marshal.GetPInvokeErrorMessage(errno)} (errno {errno}).");
    }

    public int Read(byte[] buffer, int timeoutMs)
    {
        ObjectDisposedException.ThrowIf(_fd < 0, this);
        var p = new PollFd { Fd = _fd, Events = PollIn };
        int r = Native.poll(ref p, (nuint)1, timeoutMs);
        if (r < 0)
            return Marshal.GetLastPInvokeError() == EIntr ? 0 : throw Error("Waiting on the virtual serial port failed");
        if (r == 0)
            return 0;
        if ((p.REvents & PollNval) != 0)
            throw new ObjectDisposedException(nameof(PseudoTerminal));
        if ((p.REvents & (PollIn | PollHup | PollErr)) == 0)
            return 0;
        // read even on a hang-up: bytes the application wrote just before it closed come first
        nint n = Native.read(_fd, buffer, buffer.Length);
        if (n > 0)
            return (int)n;
        if (n == 0)
            return -1; // macOS: nobody has the slave open
        int errno = Marshal.GetLastPInvokeError();
        if (errno == EIo)
            return -1; // Linux: nobody has the slave open
        if (errno == EAgain || errno == EIntr)
            return (p.REvents & PollHup) != 0 ? -1 : 0;
        throw Error("Reading the virtual serial port failed");
    }

    /// <summary>
    /// The application has just opened its end. macOS resets the line settings when the slave is opened with nobody else
    /// holding it, and there the master shares them: set raw mode again through the master, or device bytes would be
    /// echoed back as "application" bytes and relayed to the device, and CR/LF changed. Then drop device bytes queued
    /// while nobody had the port open (Linux keeps them for the next opener). The application can still change the mode
    /// itself, as serial libraries do; a short window remains between its open() and this call.
    /// </summary>
    public void ApplicationOpened()
    {
        if (_fd < 0)
            return;
        var termios = new byte[512];
        if (Native.tcgetattr(_fd, termios) == 0)
        {
            Native.cfmakeraw(termios);
            Native.tcsetattr(_fd, 0 /* TCSANOW */, termios);
        }
        Native.tcflush(_fd, TcOFlush);
    }

    /// <summary>True when nobody has the slave open (a hang-up on the master).</summary>
    private bool HungUp()
    {
        var p = new PollFd { Fd = _fd, Events = 0 };
        return Native.poll(ref p, (nuint)1, 0) > 0 && (p.REvents & PollHup) != 0;
    }

    public bool Write(byte[] data)
    {
        if (_fd < 0)
            return false;
        // Linux accepts writes with nobody on the slave and hands them to the next program that opens it: don't
        if (HungUp())
            return false;
        int done = 0;
        var rest = data;
        while (done < data.Length)
        {
            if (done > 0)
                rest = data[done..];
            nint n = Native.write(_fd, rest, rest.Length);
            if (n > 0)
            {
                done += (int)n;
                continue;
            }
            int errno = Marshal.GetLastPInvokeError();
            if (errno == EIntr)
                continue;
            if (errno != EAgain)
                return false; // EIO (and macOS's ENXIO-like codes): nobody has the slave open
            // the application isn't reading: wait a little for room, then give up rather than block the relay
            var p = new PollFd { Fd = _fd, Events = PollOut };
            if (Native.poll(ref p, (nuint)1, 500) <= 0 || (p.REvents & PollOut) == 0)
                return false;
        }
        return true;
    }

    public void Dispose()
    {
        if (_fd >= 0)
        {
            Native.close(_fd);
            _fd = -1;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short REvents;
    }

    // DllImport (not LibraryImport): the project doesn't allow unsafe code. All of these are plain, non-variadic calls
    // (open is variadic, but only for its mode argument, which is never passed here). "libc" maps to libc.so.6 on Linux.
    private static class Native
    {
        [DllImport("libc", SetLastError = true)] public static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
        [DllImport("libc", SetLastError = true)] public static extern int close(int fd);
        [DllImport("libc", SetLastError = true)] public static extern int grantpt(int fd);
        [DllImport("libc", SetLastError = true)] public static extern int unlockpt(int fd);
        [DllImport("libc", SetLastError = true)] public static extern int ptsname_r(int fd, byte[] buf, nuint len);
        [DllImport("libc", SetLastError = true)] public static extern int tcgetattr(int fd, byte[] termios);
        [DllImport("libc", SetLastError = true)] public static extern int tcsetattr(int fd, int action, byte[] termios);
        [DllImport("libc")] public static extern void cfmakeraw(byte[] termios);
        [DllImport("libc", SetLastError = true)] public static extern nint read(int fd, byte[] buf, nint count);
        [DllImport("libc", SetLastError = true)] public static extern nint write(int fd, byte[] buf, nint count);
        // nfds_t: unsigned long on glibc, unsigned int on macOS; passed in a register either way
        [DllImport("libc", SetLastError = true)] public static extern int poll(ref PollFd fds, nuint nfds, int timeout);
        [DllImport("libc", SetLastError = true)] public static extern int tcflush(int fd, int queue);
    }
}

/// <summary>
/// Gekpull's end of a virtual serial pair made by a driver (com0com on Windows, or any pair on other systems): opened as
/// an ordinary serial port. The pair has no way to say whether the application has the other end open.
/// </summary>
public sealed class SerialApplicationSide : IApplicationSide
{
    private readonly SerialPort _port;

    public SerialApplicationSide(string portName, int baud, Parity parity, int dataBits, StopBits stopBits)
    {
        if (string.IsNullOrWhiteSpace(portName))
            throw new ArgumentException("Enter Gekpull's end of the virtual serial pair (e.g. COM20 of a com0com pair COM20 ↔ COM21).");
        _port = new SerialPort(portName.Trim(), baud, parity, dataBits, stopBits)
        {
            ReadTimeout = 50,
            WriteTimeout = 1000,
            ReadBufferSize = 64 * 1024,
            Handshake = Handshake.None,
        };
        try
        {
            _port.Open();
        }
        catch
        {
            _port.Dispose();
            throw;
        }
    }

    public string Path => _port.PortName;
    public bool CanTellConnection => false;

    public int Read(byte[] buffer, int timeoutMs)
    {
        try
        {
            return _port.Read(buffer, 0, buffer.Length);
        }
        catch (TimeoutException)
        {
            return 0;
        }
    }

    public bool Write(byte[] data)
    {
        try
        {
            _port.Write(data, 0, data.Length);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    public void Dispose() => _port.Dispose();
}
