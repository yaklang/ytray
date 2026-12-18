#nullable enable
using System;
using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace YTray.Core
{
    internal static class McpListener
    {
        private const uint HandleFlagInherit = 0x00000001;

        // .NET Framework starts redirected processes with inheritable handles.
        // Clear the flag before binding so a browser cannot keep our port alive.
        internal static void Start(TcpListener listener, int backlog = int.MaxValue)
        {
            if (!SetHandleInformation(listener.Server.Handle, HandleFlagInherit, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法保护 MCP 的监听句柄。");
            listener.Start(backlog);
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
    }
}
