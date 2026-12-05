using System.Runtime.InteropServices;

namespace NextShare.Windows.Input;

public sealed class RemoteInputInjector
{
    private const int InvalidInput = 400;
    private const uint InputKeyboard = 1;
    private const uint KeyUp = 0x0002;
    private const uint ExtendedKey = 0x0001;
    private const uint ScanCode = 0x0004;
    private const uint MouseMove = 0x0001;
    private const uint LeftDown = 0x0002;
    private const uint LeftUp = 0x0004;
    private const uint RightDown = 0x0008;
    private const uint RightUp = 0x0010;
    private const uint MiddleDown = 0x0020;
    private const uint MiddleUp = 0x0040;
    private const uint XDown = 0x0080;
    private const uint XUp = 0x0100;
    private const uint Wheel = 0x0800;
    private const uint HWheel = 0x1000;

    private readonly object sync = new();
    private readonly HashSet<int> pressedKeys = [];
    private readonly HashSet<int> pressedMouseButtons = [];

    public int PressedKeyCount
    {
        get
        {
            lock (sync)
            {
                return pressedKeys.Count;
            }
        }
    }

    public int PressedMouseButtonCount
    {
        get
        {
            lock (sync)
            {
                return pressedMouseButtons.Count;
            }
        }
    }

    public int InjectKey(int hidKey, int action)
    {
        if (!HidKeyMap.TryGetWindowsKey(hidKey, out WindowsKey key) || action is not (1 or 2))
        {
            return InvalidInput;
        }

        lock (sync)
        {
            int result = Send(new RemoteInput
            {
                Type = InputKeyboard,
                Union = new RemoteInputUnion
                {
                    Keyboard = new RemoteKeyboardInput
                    {
                        VirtualKey = key.VirtualKey,
                        ScanCode = (ushort)MapVirtualKey(key.VirtualKey, 0),
                        Flags = (action == 2 ? KeyUp : 0) | (key.IsExtended ? ExtendedKey : 0) | ScanCode
                    }
                }
            });
            if (result == 0)
            {
                if (action == 1)
                {
                    pressedKeys.Add(hidKey);
                }
                else
                {
                    pressedKeys.Remove(hidKey);
                }
            }
            return result;
        }
    }

    public int InjectMouseMove(double deltaX, double deltaY)
    {
        if (!TryGetInt32(deltaX, out int x) || !TryGetInt32(deltaY, out int y))
        {
            return InvalidInput;
        }

        return Send(new RemoteInput
        {
            Type = 0,
            Union = new RemoteInputUnion
            {
                Mouse = new RemoteMouseInput { DeltaX = x, DeltaY = y, Flags = MouseMove }
            }
        });
    }

    public int InjectMouseButton(int button, int action)
    {
        if (action is not (1 or 2))
        {
            return InvalidInput;
        }

        uint downFlag;
        uint upFlag;
        uint data = 0;
        switch (button)
        {
            case 1:
                downFlag = LeftDown;
                upFlag = LeftUp;
                break;
            case 2:
                downFlag = RightDown;
                upFlag = RightUp;
                break;
            case 3:
                downFlag = MiddleDown;
                upFlag = MiddleUp;
                break;
            case 4:
            case 5:
                downFlag = XDown;
                upFlag = XUp;
                data = (uint)(button - 3);
                break;
            default:
                return InvalidInput;
        }

        lock (sync)
        {
            int result = Send(new RemoteInput
            {
                Type = 0,
                Union = new RemoteInputUnion
                {
                    Mouse = new RemoteMouseInput
                    {
                        Data = data,
                        Flags = action == 1 ? downFlag : upFlag
                    }
                }
            });
            if (result == 0)
            {
                if (action == 1)
                {
                    pressedMouseButtons.Add(button);
                }
                else
                {
                    pressedMouseButtons.Remove(button);
                }
            }
            return result;
        }
    }

    public int InjectMouseWheel(double deltaX, double deltaY)
    {
        int result = InjectMouseWheelDelta(deltaY, false);
        return result != 0 ? result : InjectMouseWheelDelta(deltaX, true);
    }

    public int ReleaseAll()
    {
        lock (sync)
        {
            int firstError = 0;
            foreach (int key in pressedKeys.ToArray())
            {
                int result = InjectKey(key, 2);
                if (result != 0 && firstError == 0)
                {
                    firstError = result;
                }
            }
            foreach (int button in pressedMouseButtons.ToArray())
            {
                int result = InjectMouseButton(button, 2);
                if (result != 0 && firstError == 0)
                {
                    firstError = result;
                }
            }
            pressedKeys.Clear();
            pressedMouseButtons.Clear();
            return firstError;
        }
    }

    private static int InjectMouseWheelDelta(double delta, bool horizontal)
    {
        if (!TryGetInt32(delta, out int value))
        {
            return InvalidInput;
        }
        if (value == 0)
        {
            return 0;
        }

        return Send(new RemoteInput
        {
            Type = 0,
            Union = new RemoteInputUnion
            {
                Mouse = new RemoteMouseInput
                {
                    Data = unchecked((uint)value),
                    Flags = horizontal ? HWheel : Wheel
                }
            }
        });
    }

    private static bool TryGetInt32(double value, out int result)
    {
        if (!double.IsFinite(value) || value < int.MinValue || value > int.MaxValue)
        {
            result = 0;
            return false;
        }
        result = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        return true;
    }

    private static int Send(RemoteInput input)
    {
        RemoteInput[] inputs = [input];
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<RemoteInput>());
        if (sent == inputs.Length)
        {
            return 0;
        }
        int error = Marshal.GetLastWin32Error();
        return error == 0 ? InvalidInput : error;
    }

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint inputCount, RemoteInput[] inputs, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct RemoteInput
    {
        public uint Type;
        public RemoteInputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct RemoteInputUnion
    {
        [FieldOffset(0)] public RemoteMouseInput Mouse;
        [FieldOffset(0)] public RemoteKeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RemoteMouseInput
    {
        public int DeltaX;
        public int DeltaY;
        public uint Data;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RemoteKeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }
}
