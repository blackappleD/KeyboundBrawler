using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace KeyboundBrawler;

// Posts keyboard messages to the game window, so it works even when the window is not focused.
public static class KeySender
{
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint WmChar = 0x0102;
    private const int VkReturn = 0x0D;
    private const int VkBack = 0x08;

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    // A Chinese/Japanese/Korean IME left in its native mode eats the posted Enter (and the letters),
    // so nothing is sent until the user presses Shift to switch it to English. Close the IME while we
    // type and reopen it afterwards. Must run on the game's main thread, which owns the window.
    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hWnd);

    [DllImport("imm32.dll")]
    private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hImc);

    [DllImport("imm32.dll")]
    private static extern bool ImmGetOpenStatus(IntPtr hImc);

    [DllImport("imm32.dll")]
    private static extern bool ImmSetOpenStatus(IntPtr hImc, bool open);

    private static bool imeClosedByUs;

    // Closes the window's IME if it is open; remembers to reopen it in RestoreIme.
    public static void SuppressIme()
    {
        var hWnd = Window;
        if (hWnd == IntPtr.Zero) return;
        var imc = ImmGetContext(hWnd);
        if (imc == IntPtr.Zero) return;
        try
        {
            if (!ImmGetOpenStatus(imc)) return;
            if (ImmSetOpenStatus(imc, false) && !imeClosedByUs)
            {
                imeClosedByUs = true;
                Plugin.Log.Info("[auto] IME was on, turned it off while typing");
            }
        }
        finally
        {
            ImmReleaseContext(hWnd, imc);
        }
    }

    // Reopens the IME if SuppressIme closed it.
    public static void RestoreIme()
    {
        ReleaseShift();
        if (!imeClosedByUs) return;
        imeClosedByUs = false;
        var hWnd = Window;
        if (hWnd == IntPtr.Zero) return;
        var imc = ImmGetContext(hWnd);
        if (imc == IntPtr.Zero) return;
        ImmSetOpenStatus(imc, true);
        ImmReleaseContext(hWnd, imc);
        Plugin.Log.Info("[auto] IME turned back on");
    }

    private static IntPtr window;

    private static IntPtr Window
    {
        get
        {
            if (window == IntPtr.Zero)
                window = Process.GetCurrentProcess().MainWindowHandle;
            return window;
        }
    }

    public static void Char(char c)
    {
        GameInput.MarkActive();
        SuppressIme();
        HoldShift();
        PostMessageW(Window, WmChar, c, 1);
    }

    // The minigame opens its input box through the game's own keybind handling, which reads real
    // keyboard input; a posted WM_KEYDOWN Enter is not seen there, so the box stayed shut until the
    // user pressed any real key. When the game window is in front, send Enter as real input instead;
    // otherwise fall back to posting it (works once the box is open, and while unfocused).
    public static void Enter()
    {
        if (!IsGameForeground())
        {
            Key(VkReturn, 0x1C);
            return;
        }
        GameInput.MarkActive();
        SuppressIme();
        HoldShift();
        var inputs = new[]
        {
            KeyInput(VkReturn, 0x1C, 0),
            KeyInput(VkReturn, 0x1C, KeyEventFKeyUp),
        };
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            Key(VkReturn, 0x1C);
    }

    // On the CN client the posted characters only reach the minigame box while Shift is down (the
    // user found that holding Shift makes auto-play work; a single press only helped for a while).
    // So hold Shift as real input while we type with the game in front, and let go as soon as the
    // game loses focus, another text box (chat) takes over, or the match / auto-play ends.
    private const int VkShift = 0x10;
    private static bool shiftHeld;

    public static void HoldShift()
    {
        if (shiftHeld) return;
        if (!IsGameForeground()) return;
        var inputs = new[] { KeyInput(VkShift, 0x2A, 0) };
        if (SendInput(1, inputs, Marshal.SizeOf<Input>()) == 1)
        {
            shiftHeld = true;
            Plugin.Log.Info("[auto] Holding Shift while typing");
        }
    }

    public static void ReleaseShift()
    {
        if (!shiftHeld) return;
        shiftHeld = false;
        var inputs = new[] { KeyInput(VkShift, 0x2A, KeyEventFKeyUp) };
        SendInput(1, inputs, Marshal.SizeOf<Input>());
        Plugin.Log.Info("[auto] Released Shift");
    }

    // Called every frame: never leave Shift down for another window.
    public static void ReleaseShiftIfBackground()
    {
        if (shiftHeld && !IsGameForeground()) ReleaseShift();
    }

    private static bool IsGameForeground()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        GetWindowThreadProcessId(fg, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    private static Input KeyInput(int vk, int scanCode, uint flags) => new()
    {
        Type = InputKeyboard,
        Ki = new KeybdInput { Vk = (ushort)vk, Scan = (ushort)scanCode, Flags = flags },
    };

    private const uint InputKeyboard = 1;
    private const uint KeyEventFKeyUp = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    // INPUT: the union is sized by MOUSEINPUT, so pad it to that size.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public KeybdInput Ki;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    // The minigame box ignores a bare Backspace key press; it deletes on the backspace character.
    // Sending both may delete twice, which is harmless because we only clear whole words.
    public static void Backspace()
    {
        Key(VkBack, 0x0E);
        PostMessageW(Window, WmChar, VkBack, 1 | 0x0E << 16);
    }

    private static void Key(int vk, int scanCode)
    {
        GameInput.MarkActive();
        SuppressIme();
        HoldShift();
        PostMessageW(Window, WmKeyDown, vk, 1 | scanCode << 16);
        PostMessageW(Window, WmKeyUp, vk, unchecked((int)0xC0000001) | scanCode << 16);
    }
}
