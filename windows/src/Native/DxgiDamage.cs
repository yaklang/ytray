#nullable enable
using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace YTray.Native
{
    // Read Desktop Duplication metadata only. The output texture is never mapped,
    // copied or retained. Pixels are read separately from the checked HWND client.
    internal sealed class DxgiDamage : IDisposable
    {
        private IntPtr _duplication;
        private const int WaitTimeout = unchecked((int)0x887a0027);

        internal DxgiDamage(Rectangle screen)
        {
            IntPtr device = default, dxgi = default, adapter = default;
            try {
                Check(D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, out device, IntPtr.Zero, IntPtr.Zero));
                dxgi = Query(device, "54ec77fa-1377-44e6-8c32-88fd5f44c84c"); // IDXGIDevice
                Check(Method<GetAdapter>(dxgi, 7)(dxgi, out adapter));
                var enumerate = Method<EnumOutputs>(adapter, 7);
                for (uint index = 0; ; index++) {
                    Check(enumerate(adapter, index, out var output));
                    IntPtr output1 = default;
                    try {
                        Check(Method<GetDesc>(output, 7)(output, out var desc));
                        if (desc.Attached == 0 || desc.Rotation != 1 || desc.Bounds.Area != screen) continue;
                        output1 = Query(output, "00cddea8-939b-4b83-a340-a685226666cc"); // IDXGIOutput1
                        Check(Method<DuplicateOutput>(output1, 22)(output1, device, out _duplication));
                        return;
                    } finally { Release(ref output1); Release(ref output); }
                }
            } finally { Release(ref adapter); Release(ref dxgi); Release(ref device); }
        }

        internal Rectangle Next(Rectangle client, bool first)
        {
            var hr = Method<AcquireNextFrame>(_duplication, 8)(_duplication, first ? 80u : 0u, out var info, out var texture);
            if (!first && hr == WaitTimeout) return Rectangle.Empty;
            Check(hr);
            try {
                if (info.Masked != 0) throw new InvalidOperationException("Protected content");
                if (first || info.Bytes > 65536) return client;
                if (info.Bytes == 0) return info.Presented == 0 ? Rectangle.Empty : client;
                var update = Rectangle.Empty;
                var data = Marshal.AllocHGlobal((int)info.Bytes);
                try {
                    // Move records start with a source POINT and end with the
                    // destination RECT. Re-read both ends from the current screen.
                    Check(Method<GetRects>(_duplication, 10)(_duplication, info.Bytes, data, out var moved));
                    if (moved > info.Bytes || moved % 24 != 0) return client;
                    for (int i = 0; i < moved; i += 24) {
                        var destination = Marshal.PtrToStructure<NativeRect>(data + i + 8).Area;
                        var source = new Point(Marshal.ReadInt32(data, i), Marshal.ReadInt32(data, i + 4));
                        update = Include(client, update, new Rectangle(source, destination.Size));
                        update = Include(client, update, destination);
                    }
                    Check(Method<GetRects>(_duplication, 9)(_duplication, info.Bytes, data, out var dirty));
                    if (dirty > info.Bytes || dirty % 16 != 0 || (dirty == 0 && moved == 0 && info.Presented != 0)) return client;
                    for (int i = 0; i < dirty; i += 16)
                        update = Include(client, update, Marshal.PtrToStructure<NativeRect>(data + i).Area);
                    return update;
                } finally { Marshal.FreeHGlobal(data); }
            } finally {
                Release(ref texture);
                Check(Method<ReleaseFrame>(_duplication, 14)(_duplication));
            }
        }

        internal static Rectangle Include(Rectangle client, Rectangle previous, Rectangle area)
        {
            var part = Rectangle.Intersect(client, area);
            if (part.Width <= 0 || part.Height <= 0) return previous;
            return previous.IsEmpty ? part : Rectangle.Union(previous, part);
        }

        public void Dispose() => Release(ref _duplication);
        private static void Release(ref IntPtr value)
        {
            if (value != IntPtr.Zero) Marshal.Release(value);
            value = IntPtr.Zero;
        }
        private static void Check(int hr) { if (hr < 0) throw new COMException("Desktop duplication unavailable", hr); }
        private static IntPtr Query(IntPtr obj, string interfaceId)
        {
            var iid = new Guid(interfaceId);
            Check(Marshal.QueryInterface(obj, ref iid, out var result));
            return result;
        }

        // Windows SDK dxgi.h / dxgi1_2.h. Method indexes include IUnknown.
        private static T Method<T>(IntPtr self, int slot) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(self), slot * IntPtr.Size));

        [StructLayout(LayoutKind.Sequential)] private struct NativeRect
        {
            internal int Left, Top, Right, Bottom;
            internal Rectangle Area => Rectangle.FromLTRB(Left, Top, Right, Bottom);
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct OutputDesc
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Name;
            internal NativeRect Bounds;
            internal int Attached, Rotation;
            internal IntPtr Monitor;
        }
        [StructLayout(LayoutKind.Sequential)] private struct FrameInfo
        {
            internal long Presented, PointerTime;
            internal uint Frames, Coalesced, Masked;
            internal int X, Y, Visible;
            internal uint Bytes, PointerBytes;
        }
        [DllImport("d3d11.dll", ExactSpelling = true)]
        private static extern int D3D11CreateDevice(IntPtr adapter, uint driver, IntPtr software, uint flags, IntPtr levels,
            uint count, uint sdk, out IntPtr device, IntPtr level, IntPtr context);
        private delegate int GetAdapter(IntPtr self, out IntPtr adapter);
        private delegate int EnumOutputs(IntPtr self, uint index, out IntPtr output);
        private delegate int GetDesc(IntPtr self, out OutputDesc desc);
        private delegate int DuplicateOutput(IntPtr self, IntPtr device, out IntPtr duplication);
        private delegate int AcquireNextFrame(IntPtr self, uint timeout, out FrameInfo info, out IntPtr resource);
        private delegate int GetRects(IntPtr self, uint size, IntPtr buffer, out uint used);
        private delegate int ReleaseFrame(IntPtr self);
    }
}
