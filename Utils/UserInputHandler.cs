using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Collections.Concurrent;
using CS2GameHelper.Core;
using CS2GameHelper.Core.Data;
using Point = System.Drawing.Point;

namespace CS2GameHelper.Utils
{
    public enum MouseMessages
    {
        WmMouseMove = 0x0200,
        WmLButtonDown = 0x0201,
        WmLButtonUp = 0x0202,
        WmRButtonDown = 0x0204,
        WmRButtonUp = 0x0205,
        WmMButtonDown = 0x0207,
        WmMButtonUp = 0x0208,
        WmXButtonDown = 0x020B,
        WmXButtonUp = 0x020C
    }

    public enum KeyboardMessages
    {
        WmKeyDown = 0x0100,
        WmKeyUp = 0x0101,
        WmSysKeyDown = 0x0104,
        WmSysKeyUp = 0x0105
    }

    public class UserInputHandler : IDisposable
    {
        public Point LastMouseDelta { get; private set; }
        public DateTime LastMouseMoveTime { get; private set; }
        public bool IsLeftMouseDown { get; private set; }
        public bool IsRightMouseDown { get; private set; }

        private readonly ConcurrentDictionary<Keys, byte> _pressedKeys = new();
        private GlobalHook? _mouseHook;
        private GlobalHook? _keyboardHook;
        private int _lastMouseX, _lastMouseY;
        private readonly Thread _hookThread;
        private readonly ManualResetEventSlim _hooksReady = new(false);
        private volatile bool _isDisposed;

        public bool IsHooksInstalled { get; private set; }

        public UserInputHandler()
        {
            // Низкоуровневые хуки вызываются через очередь сообщений потока,
            // который их установил, поэтому держим их на выделенном потоке с насосом сообщений.
            _hookThread = new Thread(HookThreadMain)
            {
                Name = "InputHookThread",
                IsBackground = true
            };
            _hookThread.SetApartmentState(ApartmentState.STA);
            _hookThread.Start();
            _hooksReady.Wait(2000);
        }

        private void HookThreadMain()
        {
            try
            {
                _mouseHook = new GlobalHook(HookType.WH_MOUSE_LL, MouseHookCallback);
                _keyboardHook = new GlobalHook(HookType.WH_KEYBOARD_LL, KeyboardHookCallback);
                IsHooksInstalled = _mouseHook.HookHandle != IntPtr.Zero && _keyboardHook.HookHandle != IntPtr.Zero;
                Console.WriteLine($"[Input] hooks installed: mouse={_mouseHook.HookHandle != IntPtr.Zero}, keyboard={_keyboardHook.HookHandle != IntPtr.Zero}");
            }
            catch (Exception ex)
            {
                IsHooksInstalled = false;
                Console.WriteLine($"[Input] hook install failed: {ex.Message}");
            }
            finally
            {
                _hooksReady.Set();
            }

            var msg = default(User32.MSG);
            while (!_isDisposed)
            {
                while (User32.PeekMessage(out msg, IntPtr.Zero, 0, 0, 1))
                {
                    User32.TranslateMessage(ref msg);
                    User32.DispatchMessage(ref msg);
                }
                Thread.Sleep(1);
            }

            try
            {
                _mouseHook?.Dispose();
                _keyboardHook?.Dispose();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Input] hook dispose failed: {ex.Message}");
            }
            _mouseHook = null;
            _keyboardHook = null;
        }

        private const uint LlmhfInjected = 0x01;
        private const uint LlkhfInjected = 0x10;

        private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                var msg = (MouseMessages)wParam;
                var mouseStruct = Marshal.PtrToStructure<User32.MSLLHOOKSTRUCT>(lParam);

                if ((mouseStruct.Flags & LlmhfInjected) != 0)
                    return User32.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);

                switch (msg)
                {
                    case MouseMessages.WmMouseMove:
                        var dx = mouseStruct.Point.X - _lastMouseX;
                        var dy = mouseStruct.Point.Y - _lastMouseY;
                        LastMouseDelta = new Point(dx, dy);
                        LastMouseMoveTime = DateTime.Now;
                        _lastMouseX = mouseStruct.Point.X;
                        _lastMouseY = mouseStruct.Point.Y;
                        break;

                    case MouseMessages.WmLButtonDown:
                        IsLeftMouseDown = true;
                        _pressedKeys[Keys.LButton] = 0;
                        break;
                    case MouseMessages.WmLButtonUp:
                        IsLeftMouseDown = false;
                        _pressedKeys.TryRemove(Keys.LButton, out _);
                        break;
                    case MouseMessages.WmRButtonDown:
                        IsRightMouseDown = true;
                        _pressedKeys[Keys.RButton] = 0;
                        break;
                    case MouseMessages.WmRButtonUp:
                        IsRightMouseDown = false;
                        _pressedKeys.TryRemove(Keys.RButton, out _);
                        break;
                    case MouseMessages.WmMButtonDown:
                        _pressedKeys[Keys.MButton] = 0;
                        break;
                    case MouseMessages.WmMButtonUp:
                        _pressedKeys.TryRemove(Keys.MButton, out _);
                        break;
                    case MouseMessages.WmXButtonDown:
                    case MouseMessages.WmXButtonUp:
                        var xButton = (mouseStruct.MouseData >> 16) == 2 ? Keys.XButton2 : Keys.XButton1;
                        if (msg == MouseMessages.WmXButtonDown)
                            _pressedKeys[xButton] = 0;
                        else
                            _pressedKeys.TryRemove(xButton, out _);
                        break;
                }
            }

            return User32.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                var keyboardStruct = Marshal.PtrToStructure<User32.KBDLLHOOKSTRUCT>(lParam);
                if ((keyboardStruct.Flags & LlkhfInjected) != 0)
                    return User32.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);

                var key = (Keys)keyboardStruct.VkCode;
                var msg = (KeyboardMessages)wParam;

                if (msg == KeyboardMessages.WmKeyDown || msg == KeyboardMessages.WmSysKeyDown)
                {
                    _pressedKeys[key] = 0;
                }
                else if (msg == KeyboardMessages.WmKeyUp || msg == KeyboardMessages.WmSysKeyUp)
                {
                    _pressedKeys.TryRemove(key, out _);
                }
            }

            return User32.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        // 🔑 ЭТОТ МЕТОД БЫЛ ГЛАВНЫМ — ТЕПЕРЬ ОН РАБОТАЕТ!
        public bool IsKeyDown(Keys key)
        {
            return _pressedKeys.ContainsKey(key);
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            try { _hookThread.Join(2000); } catch { }
            _hooksReady.Dispose();
            _pressedKeys.Clear();
        }
    }
}