#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using YTray.Core.SystemControl;
using YTray.Models;

namespace YTray.Native
{
    internal static class WindowsNativeInput
    {
        [StructLayout(LayoutKind.Sequential)] private struct Input { internal uint Type; internal InputUnion Data; }
        [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] internal Mouse Mouse; [FieldOffset(0)] internal Keyboard Keyboard; }
        [StructLayout(LayoutKind.Sequential)] private struct Mouse { internal int X, Y; internal uint Wheel, Flags, Time; internal UIntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)] private struct Keyboard { internal ushort Key, Scan; internal uint Flags, Time; internal UIntPtr Extra; }
        private static Input Key(ushort key, bool up = false) => new Input { Type = 1, Data = new InputUnion { Keyboard = new Keyboard { Key = key, Flags = up ? 2u : 0u } } };
        // Act and its native input calls run synchronously on one worker thread.
        // A cursor move need not advance the session timestamp. Keep the original
        // position across all batches, including while SendInput updates that timestamp.
        [ThreadStatic] private static ForegroundGuard? _guard;
        [StructLayout(LayoutKind.Sequential)] private struct LastInput { internal uint Size, Time; }
        [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput input);
        private static uint LastInputTime()
        {
            var input = new LastInput { Size = (uint)Marshal.SizeOf(typeof(LastInput)) };
            if (!GetLastInputInfo(ref input)) throw new ControlException("InputUnavailable", "无法检查当前输入状态");
            return input.Time;
        }

        internal sealed class ForegroundGuard : IDisposable
        {
            private readonly Func<uint> _clock;
            private readonly WindowsAutomation.NativePoint _origin;
            private readonly bool _desktop;
            private uint _baseline;
            private bool _sent;
            internal ForegroundGuard(Func<uint>? clock = null)
            {
                _clock = clock ?? LastInputTime;
                _baseline = _clock();
                _desktop = clock == null;
                if (_desktop && !GetCursorPos(out _origin))
                    throw new ControlException("InputUnavailable", "无法确认鼠标位置，请重新观察。");
                _guard = this;
            }
            internal void Check()
            {
                if (_clock() != _baseline || _desktop && (!GetCursorPos(out var point)
                    || point.X != _origin.X || point.Y != _origin.Y || UserHoldingInput()))
                    throw new ControlException("UserIntervened", "检测到其他输入，已停止后续操作，请重新观察。", _sent ? "Unknown" : "NotStarted");
            }
            private static bool UserHoldingInput()
            {
                static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;
                // A held pointer button or modifier can change the meaning of
                // the next gesture even when there have been no recent events.
                return Down(1) || Down(2) || Down(4) || Down(16) || Down(17) || Down(18) || Down(91) || Down(92);
            }
            internal void Submitted()
            {
                _sent = true;
                _baseline = _clock(); // SendInput also advances the timestamp.
            }
            public void Dispose() { _guard = null; }
        }

        // A shortcut is downs followed by the matching ups in reverse order.
        // Unicode text consists of independent down/up pairs.
        internal static int PendingKeyUps(int sent, int count, bool unicode) =>
            unicode ? sent % 2 : Math.Min(sent, count - sent);

        private static void Send(params Input[] inputs)
        {
            _guard?.Check();
            var size = Marshal.SizeOf(typeof(Input));
            var sent = (int)SendInput((uint)inputs.Length, inputs, size);
            if (sent == inputs.Length) { _guard?.Submitted(); return; }
            if (sent > 0) {
                if (inputs[0].Type == 1) {
                    var unicode = (inputs[0].Data.Keyboard.Flags & 4) != 0;
                    var pending = PendingKeyUps(sent, inputs.Length, unicode);
                    if (pending > 0) SendInput((uint)pending, inputs.Skip(unicode ? sent : inputs.Length - pending).Take(pending).ToArray(), size);
                } else {
                    // Release a partially submitted gesture. Never move the pointer again.
                    var down = 0u;
                    for (var i = 0; i < sent; i++) {
                        var flags = inputs[i].Data.Mouse.Flags;
                        if ((flags & 0x2a) != 0) down = flags & 0x2a;
                        if ((flags & 0x54) != 0) down = 0;
                    }
                    if (down != 0) SendInput(1, new[] { MouseEvent(down << 1) }, size);
                }
            }
            throw new ControlException("InputFailed", "Windows 未能完整发送输入，请重新观察。", sent == 0 ? "NotStarted" : "Unknown");
        }
        internal static bool TrySendEmptyMouseInput()
        {
            // An INPUT_MOUSE packet with no flags does not move the pointer or press a button.
            return SendInput(1, new Input[1], Marshal.SizeOf(typeof(Input))) == 1;
        }
        internal static ushort KeyCode(string input)
        {
            var key = input.Trim().ToLowerInvariant();
            if (key.Length == 1 && key[0] >= 'a' && key[0] <= 'z') return (ushort)char.ToUpperInvariant(key[0]);
            if (key.Length == 1 && key[0] >= '0' && key[0] <= '9') return key[0];
            if (key.StartsWith("f", StringComparison.Ordinal) && int.TryParse(key.Substring(1), out var function) && function >= 1 && function <= 24) return (ushort)(0x70 + function - 1);
            switch (key) {
                case "return": case "enter": return 13; case "tab": return 9; case "escape": case "esc": return 27;
                case "backspace": return 8; case "delete": case "del": return 46; case "insert": return 45;
                case "space": return 32; case "left": case "arrowleft": return 37; case "up": case "arrowup": return 38;
                case "right": case "arrowright": return 39; case "down": case "arrowdown": return 40;
                case "home": return 36; case "end": return 35; case "pageup": case "pgup": return 33; case "pagedown": case "pgdn": return 34;
                case "ctrl": case "control": return 17; case "shift": return 16; case "alt": return 18;
                case "win": case "windows": case "meta": return 91;
                case "plus": case "+": return 0xBB; case "minus": case "-": return 0xBD;
                default: throw new ControlException("InvalidKey", "不支持的按键：" + input);
            }
        }
        internal static void RequireForeground(IntPtr window, WindowsControlTarget? popup = null)
        {
            _guard?.Check();
            popup?.RequireVisibleOwned();
            var foreground = GetForegroundWindow();
            if (window != IntPtr.Zero && foreground != window && popup?.IsOwnedBy(foreground) != true)
                throw new ControlException("FocusChanged", "前台窗口已变化，请重新观察后继续");
        }
        internal static void Click(IntPtr window, int x, int y, string button, int count, bool foreground, WaitHandle? cancellation = null,
            bool includeOwnedWindows = true, WindowsControlTarget? popup = null)
        {
            if (foreground) {
                if ((GetAsyncKeyState(button == "right" ? 2 : button == "middle" ? 4 : 1) & 0x8000) != 0)
                    throw new ControlException("PointerBusy", "鼠标按键正被按住，请松开后重新观察。");
                var down = button == "right" ? 8u : button == "middle" ? 32u : 2u;
                for (var i = 0; i < count; i++) {
                    if (i > 0) {
                        if (cancellation == null) Thread.Sleep(70);
                        else if (cancellation.WaitOne(70)) throw ControlCancellation.Error("Unknown");
                    }
                    try { SendPointer(window, x, y, cancellation, includeOwnedWindows, popup, MouseEvent(down), MouseEvent(down << 1)); }
                    catch (ControlException error) when (i > 0 && error.ExecutionState == "NotStarted") {
                        throw new ControlException(error.Code, error.Message, "Unknown");
                    }
                }
                return;
            }
            var point = new WindowsAutomation.NativePoint { X = x, Y = y };
            ScreenToClient(window, ref point);
            var packed = new IntPtr((point.X & 0xffff) | (point.Y << 16));
            var message = button == "right" ? 0x204u : button == "middle" ? 0x207u : 0x201u;
            for (var i = 0; i < count; i++) {
                ControlCancellation.Check(cancellation, i > 0);
                Post(window, message, new IntPtr(button == "right" ? 2 : button == "middle" ? 16 : 1), packed);
                Post(window, message + 1, IntPtr.Zero, packed);
            }
        }
        internal static void Text(IntPtr window, string text, bool foreground, WaitHandle? cancellation = null, bool postCharacters = false,
            Action? recheckFocus = null)
        {
            ControlCancellation.Check(cancellation);
            if (text.Length > 65536) throw new ControlException("InvalidArguments", "一次输入最多 65536 个字符");
            if (!foreground || postCharacters) {
                var receiver = window;
                if (foreground) {
                    RequireForeground(window);
                    receiver = WindowsGuiFocus.Read(window)?.Window
                        ?? throw new ControlException("FocusChanged", "无法确认字符消息的接收窗口，请重新观察");
                }
                var sentCharacters = false;
                try {
                    for (var index = 0; index < text.Length; index++) {
                        if (foreground) {
                            RequireForeground(window);
                            if (WindowsGuiFocus.Read(window)?.Window != receiver)
                                throw new ControlException("FocusChanged", "字符消息的接收窗口已变化，请重新观察");
                        }
                        ControlCancellation.Check(cancellation, sentCharacters);
                        _guard?.Check();
                        Post(receiver, 0x102, new IntPtr(text[index]), new IntPtr(1));
                        sentCharacters = true;
                        if (char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
                            Post(receiver, 0x102, new IntPtr(text[++index]), new IntPtr(1));
                    }
                } catch (ControlException error) when (sentCharacters && error.ExecutionState == "NotStarted") {
                    throw new ControlException(error.Code, error.Message, "Unknown");
                }
                return;
            }
            const int batchSize = 256; // 128 UTF-16 units, never split a surrogate pair.
            var input = new List<Input>(Math.Min(batchSize, text.Length * 2));
            var sent = false;
            void SendTextBatch() {
                // Give the receiver a chance to process the previous batch.
                // The foreground HWND alone does not identify the focused editor.
                if (sent) {
                    if (cancellation == null) Thread.Sleep(8);
                    else cancellation.WaitOne(8); // Mark the previous batch as sent before reporting cancellation.
                    recheckFocus?.Invoke();
                }
                RequireForeground(window);
                var batch = input.ToArray();
                ControlCancellation.Check(cancellation, sent);
                Send(batch);
                sent = true;
                input.Clear();
            }
            try {
                for (var index = 0; index < text.Length; index++) {
                    var character = text[index];
                    input.Add(new Input { Type = 1, Data = new InputUnion { Keyboard = new Keyboard { Scan = character, Flags = 4 } } });
                    input.Add(new Input { Type = 1, Data = new InputUnion { Keyboard = new Keyboard { Scan = character, Flags = 6 } } });
                    if (input.Count >= batchSize && !(char.IsHighSurrogate(character) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1])))
                        SendTextBatch();
                }
                if (input.Count > 0) SendTextBatch();
            } catch (ControlException error) when (sent && error.ExecutionState == "NotStarted") {
                throw new ControlException(error.Code, error.Message, "Unknown");
            }
        }
        internal static void Press(IntPtr window, string key, IEnumerable<string> modifiers, bool foreground, WaitHandle? cancellation = null)
        {
            var code = KeyCode(key); var held = modifiers.Select(KeyCode).Distinct().ToArray();
            if (!foreground) {
                if (held.Length != 0) throw new ControlException("BackgroundUnavailable", "后台组合键不可用，请使用默认前台模式");
                var scan = MapVirtualKey(code, 0);
                ControlCancellation.Check(cancellation);
                _guard?.Check();
                Post(window, 0x100, new IntPtr(code), new IntPtr(1 | (scan << 16)));
                Post(window, 0x101, new IntPtr(code), new IntPtr(unchecked((int)(0xc0000001u | (scan << 16)))));
                return;
            }
            RequireForeground(window);
            if (held.Concat(new[] { code }).Any(k => (GetAsyncKeyState(k) & 0x8000) != 0))
                throw new ControlException("UserIntervened", "组合键正被按住，请松开后重新观察。");
            var input = new List<Input>(2 + 2 * held.Length);
            foreach (var modifier in held) input.Add(Key(modifier));
            input.Add(Key(code)); input.Add(Key(code, true));
            var release = held.Reverse().Select(modifier => Key(modifier, true)).ToArray();
            input.AddRange(release);
            var batch = input.ToArray();
            ControlCancellation.Check(cancellation);
            Send(batch);
        }
        internal static void Drag(IntPtr window, Point start, Point end, WaitHandle? cancellation)
        {
            RequireForeground(window);
            const uint leftDown = 0x0002, leftUp = 0x0004;
            if ((GetAsyncKeyState(0x01) & 0x8000) != 0)
                throw new ControlException("PointerBusy", "鼠标左键正被按住，请松开后重新观察。");
            if (start == end) throw new ControlException("InvalidCoordinates", "拖拽起点和终点必须不同。");
            if (!GetCursorPos(out var original)) throw new ControlException("InputUnavailable", "无法读取当前鼠标位置");

            var screen = System.Windows.Forms.SystemInformation.VirtualScreen;
            const int segments = 8;
            var inputs = new List<Input>(segments + 4);
            for (var step = 0; step <= segments; step++) {
                var point = new WindowsAutomation.NativePoint {
                    X = start.X + (end.X - start.X) * step / segments,
                    Y = start.Y + (end.Y - start.Y) * step / segments
                };
                if (!screen.Contains(point.X, point.Y)) throw new ControlException("InvalidCoordinates", "拖拽路径超出了当前桌面。");
                RequirePointerTarget(window, point, includeOwnedWindows: false);
                inputs.Add(AbsoluteMove(point, screen));
                if (step == 0) inputs.Add(MouseEvent(leftDown));
            }
            inputs.Add(MouseEvent(leftUp));
            inputs.Add(AbsoluteMove(original, screen));
            RequireForeground(window);
            ControlCancellation.Check(cancellation);
            // Batch the gesture and pointer restoration so physical mouse events cannot interleave.
            Send(inputs.ToArray());
        }

        internal static void Scroll(IntPtr window, int x, int y, string direction, int amount, bool foreground, WaitHandle? cancellation = null)
        {
            var horizontal = direction == "left" || direction == "right";
            var delta = checked(120 * amount * (direction == "up" || direction == "right" ? 1 : -1));
            if (foreground) {
                SendPointer(window, x, y, cancellation, true, null, MouseEvent(horizontal ? 0x1000u : 0x800u, unchecked((uint)delta)));
            } else {
                var packed = new IntPtr((x & 0xffff) | (y << 16));
                ControlCancellation.Check(cancellation);
                Post(window, horizontal ? 0x20eu : 0x20au, new IntPtr(unchecked(delta << 16)), packed);
            }
        }
        private static Input MouseEvent(uint flags, uint wheel = 0) =>
            new Input { Data = new InputUnion { Mouse = new Mouse { Flags = flags, Wheel = wheel } } };
        internal static void RequirePointerTarget(IntPtr window, WindowsAutomation.NativePoint point, bool includeOwnedWindows = true)
        {
            var root = includeOwnedWindows ? 3u : 2u;
            if (window != IntPtr.Zero && GetAncestor(WindowFromPoint(point), root) != GetAncestor(window, root))
                throw new ControlException("TargetOccluded", "目标位置被其他窗口遮挡，请重新观察");
        }
        private static void SendPointer(IntPtr window, int x, int y, WaitHandle? cancellation, bool includeOwnedWindows, WindowsControlTarget? popup, params Input[] input)
        {
            RequireForeground(window, popup);
            if (popup != null && !WindowsControlTarget.ReadBounds(window).Equals(popup.Bounds))
                throw new ControlException("ViewChanged", "弹层位置已变化，请在新画面中重新选点。");
            var point = new WindowsAutomation.NativePoint { X = x, Y = y };
            RequirePointerTarget(window, point, includeOwnedWindows);
            if (!GetCursorPos(out var original)) throw new ControlException("InputUnavailable", "无法读取当前鼠标位置");
            var screen = System.Windows.Forms.SystemInformation.VirtualScreen;
            if (!screen.Contains(x, y)) throw new ControlException("InvalidCoordinates", "目标位置不在当前桌面内");
            if (original.X == x && original.Y == y) {
                ControlCancellation.Check(cancellation);
                Send(input); return;
            }

            // Keep the move, action and restoration in one SendInput batch.
            // User mouse input is not interleaved between these events.
            var events = new Input[input.Length + 2];
            events[0] = AbsoluteMove(point, screen);
            Array.Copy(input, 0, events, 1, input.Length);
            events[events.Length - 1] = AbsoluteMove(original, screen);
            ControlCancellation.Check(cancellation);
            Send(events);
        }
        private static Input AbsoluteMove(WindowsAutomation.NativePoint point, System.Drawing.Rectangle screen)
        {
            // Aim at the pixel centre in the 65536-unit coordinate space.
            // Do not apply any out-of-batch correction after returning control.
            int Normalize(int pixel, int origin, int length) =>
                (int)Math.Max(0, Math.Min(65535, ((pixel - origin) * 65536L + 32768) / length));
            return new Input { Data = new InputUnion { Mouse = new Mouse {
                X = Normalize(point.X, screen.Left, screen.Width), Y = Normalize(point.Y, screen.Top, screen.Height),
                Flags = 0xe001 // MOVE | MOVE_NOCOALESCE | VIRTUALDESK | ABSOLUTE
            } } };
        }
        private static void Post(IntPtr window, uint message, IntPtr key, IntPtr value)
        {
            if (!PostMessage(window, message, key, value)) throw new ControlException("InputFailed", "目标窗口未接受输入", "Unknown");
        }
        [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, [In] Input[] input, int size);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out WindowsAutomation.NativePoint point);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(WindowsAutomation.NativePoint point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr window, ref WindowsAutomation.NativePoint point);
        [DllImport("user32.dll", EntryPoint = "PostMessageW", ExactSpelling = true, SetLastError = true)]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr key, IntPtr value);
        [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint kind);
    }
}
