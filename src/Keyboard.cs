using System;
using System.Runtime.InteropServices;

static class Keyboard
{
    const uint KeyUp = 2;
    const ushort Control = 0x11;

    [StructLayout(LayoutKind.Sequential)]
    struct Input
    {
        public uint Type;
        public InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KeyboardInput
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint count, Input[] inputs, int inputSize);

    static Input Key(ushort key, uint flags)
    {
        Input input = new Input();
        input.Type = 1;
        input.Data.Keyboard.Key = key;
        input.Data.Keyboard.Flags = flags;
        return input;
    }

    static void Send(Input[] inputs)
    {
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(Input))) != inputs.Length)
            MicButton.Log("Windows did not deliver the full key sequence.");
    }

    public static void Tap(ushort key) { Send(new[] { Key(key, 0), Key(key, KeyUp) }); }

    public static void Paste()
    {
        const ushort V = 0x56;
        Send(new[] { Key(Control, 0), Key(V, 0), Key(V, KeyUp), Key(Control, KeyUp) });
    }
}
