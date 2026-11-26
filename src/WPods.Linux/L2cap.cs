using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using WPods.Core;

namespace WPods.Linux;

internal interface IPacketChannel : IAsyncDisposable
{
    Task SendAsync(byte[] packet, CancellationToken ct);
    Task<byte[]> ReceiveAsync(CancellationToken ct);
}

/// <summary>Linux SOCK_SEQPACKET preserves AAP packet boundaries, unlike a byte stream.</summary>
internal sealed partial class L2cap : IPacketChannel
{
    private const int Again = 11, Interrupted = 4;
    private readonly SafeFileHandle _socket;

    internal L2cap(SafeFileHandle socket) => _socket = socket;

    public static async Task<IPacketChannel> OpenAsync(BluezDevice device, CancellationToken ct)
    {
        int fd = socket(31 /* AF_BLUETOOTH */, 5 /* SOCK_SEQPACKET */ | 0x800 /* NONBLOCK */ | 0x80000 /* CLOEXEC */, 0);
        if (fd < 0) throw Error("create Bluetooth socket");
        var channel = new L2cap(new SafeFileHandle(fd, ownsHandle: true));
        try
        {
            // Bind the adapter selected by BlueZ, important for machines with multiple radios.
            byte[] local = Address(device.AdapterAddress, 0);
            if (bind(channel._socket, local, local.Length) != 0) throw Error("bind Bluetooth adapter");
            // Encrypted connection (BT_SECURITY_MEDIUM), using the existing BlueZ pairing.
            if (setsockopt(channel._socket, 274, 4, [2, 0], 2) != 0) throw Error("secure Bluetooth connection");
            byte[] options = new byte[32];
            uint length = (uint)options.Length;
            if (getsockopt(channel._socket, 6, 1, options, ref length) != 0) throw Error("read L2CAP options");
            BinaryPrimitives.WriteUInt16LittleEndian(options.AsSpan(2), 65535); // incoming MTU
            if (setsockopt(channel._socket, 6, 1, options, length) != 0) throw Error("set L2CAP MTU");
            byte[] remote = Address(device.Address, 0x1001);
            int result = connect(channel._socket, remote, remote.Length);
            if (result != 0)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error is not (115 or Again)) throw Error("open AAP channel", error);
                await Task.Run(() => channel.Wait(4, ct), ct);
                byte[] status = new byte[4];
                uint size = 4;
                if (getsockopt(channel._socket, 1, 4, status, ref size) != 0) throw Error("read connection status");
                error = BitConverter.ToInt32(status);
                if (error != 0) throw Error("open AAP channel", error);
            }
            return channel;
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    internal static byte[] Address(string address, ushort psm)
    {
        if (!Mac.TryParse(address, out ulong value)) throw new ArgumentException("Invalid Bluetooth address.");
        byte[] bytes = new byte[14]; // sockaddr_l2, including final alignment byte
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, 31);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), psm);
        for (int i = 0; i < 6; i++) bytes[4 + i] = (byte)(value >> (i * 8));
        return bytes;
    }

    public Task SendAsync(byte[] packet, CancellationToken ct) => Task.Run(() =>
    {
        while (true)
        {
            Wait(4, ct);
            nint sent = send(_socket, packet, (nuint)packet.Length, 0x4000 /* MSG_NOSIGNAL */);
            if (sent == packet.Length) return;
            if (sent < 0 && Marshal.GetLastPInvokeError() is Again or Interrupted) continue;
            throw Error("send AAP packet");
        }
    }, ct);

    public Task<byte[]> ReceiveAsync(CancellationToken ct) => Task.Run(() =>
    {
        byte[] packet = new byte[65535];
        while (true)
        {
            Wait(1, ct);
            nint count = recv(_socket, packet, (nuint)packet.Length, 0x20 /* MSG_TRUNC */);
            if (count < 0 && Marshal.GetLastPInvokeError() is Again or Interrupted) continue;
            if (count < 0) throw Error("read AAP packet");
            if (count == 0) throw new IOException("AirPods closed the AAP channel.");
            if (count > packet.Length) throw new IOException("AAP packet exceeds the incoming MTU.");
            return packet.AsSpan(0, (int)count).ToArray();
        }
    }, ct);

    private void Wait(short events, CancellationToken ct)
    {
        // The caller cancels and awaits all operations before disposing the descriptor.
        var descriptor = new PollFd { Fd = _socket.DangerousGetHandle().ToInt32(), Events = events };
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int result = poll(ref descriptor, 1, 100);
            if (result < 0 && Marshal.GetLastPInvokeError() == Interrupted) continue;
            if (result < 0) throw Error("poll AAP channel");
            if (result == 0) continue;
            if ((descriptor.Returned & events) != 0) return;
            throw new IOException("Bluetooth connection closed or became unavailable.");
        }
    }

    public ValueTask DisposeAsync() { _socket.Dispose(); return ValueTask.CompletedTask; }

    private static IOException Error(string operation, int? errno = null) =>
        new($"Cannot {operation}: {new Win32Exception(errno ?? Marshal.GetLastPInvokeError()).Message}. "
            + "Pair and connect the AirPods in Bluetooth settings, then retry.");

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd { public int Fd; public short Events; public short Returned; }

    [LibraryImport("libc", SetLastError = true)] private static partial int socket(int domain, int type, int protocol);
    [LibraryImport("libc", SetLastError = true)] private static partial int bind(SafeFileHandle fd, byte[] address, int length);
    [LibraryImport("libc", SetLastError = true)] private static partial int connect(SafeFileHandle fd, byte[] address, int length);
    [LibraryImport("libc", SetLastError = true)] private static partial int getsockopt(SafeFileHandle fd, int level, int option, [Out] byte[] value, ref uint length);
    [LibraryImport("libc", SetLastError = true)] private static partial int setsockopt(SafeFileHandle fd, int level, int option, byte[] value, uint length);
    [LibraryImport("libc", SetLastError = true)] private static partial nint send(SafeFileHandle fd, byte[] data, nuint length, int flags);
    [LibraryImport("libc", SetLastError = true)] private static partial nint recv(SafeFileHandle fd, [Out] byte[] data, nuint length, int flags);
    [LibraryImport("libc", SetLastError = true)] private static partial int poll(ref PollFd descriptor, nuint count, int timeout);
}
