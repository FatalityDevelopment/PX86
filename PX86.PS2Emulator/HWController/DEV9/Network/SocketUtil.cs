using PX86;
using System;
using System.Net.Sockets;

namespace PX86.PS2Emulator.HWController
{
    internal static class SocketUtil
    {
        public static bool IsWouldBlock(SocketException ex)
        {
            SocketError error = ex.SocketErrorCode;
            return error == SocketError.WouldBlock ||
                   error == SocketError.IOPending ||
                   error == SocketError.NoBufferSpaceAvailable;
        }

        public static bool IsConnectPending(SocketException ex)
        {
            SocketError error = ex.SocketErrorCode;
            return error == SocketError.WouldBlock ||
                   error == SocketError.InProgress ||
                   error == SocketError.AlreadyInProgress ||
                   error == SocketError.IOPending;
        }

        public static int GetPendingError(Socket socket)
        {
            object value = socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error);
            return value is int error ? error : Convert.ToInt32(value);
        }
    }
}
