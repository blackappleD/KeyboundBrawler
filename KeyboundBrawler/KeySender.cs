using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace KeyboundBrawler;

// Posts keyboard messages to the game window, so it works even when the window is not focused or minimized.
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

    // The minigame opens its input box through the game's own keybind handling. A WM_KEYDOWN and
    // WM_KEYUP posted back to back land in the same frame, and the keybind never sees the press, so
    // the box stayed shut until the user pressed a real key. When the game window is in front, send
    // Enter as real input. Otherwise (behind other windows or minimized) post the key-down now and
    // the key-up a couple of frames later, the way a real key press arrives.
    public static void Enter()
    {
        GameInput.MarkActive();
        SuppressIme();
        HoldShift();
        if (!IsGameForeground())
        {
            PostKeyDown(VkReturn, 0x1C);
            ReleaseLater(VkReturn, 0x1C);
            return;
        }
        var inputs = new[]
        {
            KeyInput(VkReturn, 0x1C, 0),
            KeyInput(VkReturn, 0x1C, KeyEventFKeyUp),
        };
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
        {
            PostKeyDown(VkReturn, 0x1C);
            ReleaseLater(VkReturn, 0x1C);
        }
    }

    // Posted key-ups waiting for their frame: (virtual key, scan code, frame it may go out on).
    private const int KeyUpFrames = 2;
    private const int KeyUpMinMs = 30;
    private static readonly List<(int Vk, int Scan, long Frame, DateTime At)> pendingKeyUps = [];
    private static long frame;

    private static void ReleaseLater(int vk, int scanCode) =>
        pendingKeyUps.Add((vk, scanCode, frame + KeyUpFrames, DateTime.UtcNow.AddMilliseconds(KeyUpMinMs)));

    // Called every frame, auto-play on or off: sends the key-ups that are due.
    public static void Pump()
    {
        frame++;
        if (pendingKeyUps.Count == 0) return;
        var now = DateTime.UtcNow;
        for (var i = pendingKeyUps.Count - 1; i >= 0; i--)
        {
            var (vk, scan, due, at) = pendingKeyUps[i];
            if (frame < due || now < at) continue;
            PostKeyUp(vk, scan);
            pendingKeyUps.RemoveAt(i);
        }
    }

    private static void PostKeyDown(int vk, int scanCode) =>
        PostMessageW(Window, WmKeyDown, vk, 1 | scanCode << 16);

    private static void PostKeyUp(int vk, int scanCode) =>
        PostMessageW(Window, WmKeyUp, vk, unchecked((int)0xC0000001) | scanCode << 16);

    // On the CN client the posted characters only reach the minigame box while Shift is down (the
    // user found that holding Shift makes auto-play work; a single press only helped for a while).
    // With the game in front, hold Shift as real input. Real input only ever reaches the window in
    // front, so with the game in the background or minimized, post a Shift key-down to the game
    // window instead; that only touches the game and leaves the other app's keyboard alone.
    // Both are let go when another text box (chat) takes over or the match / auto-play ends.
    private const int VkShift = 0x10;
    private static bool shiftHeld;
    private static bool shiftPosted;

    public static void HoldShift()
    {
        if (IsGameForeground())
        {
            if (shiftPosted)
            {
                PostKeyUp(VkShift, 0x2A);
                shiftPosted = false;
            }
            if (shiftHeld) return;
            var inputs = new[] { KeyInput(VkShift, 0x2A, 0) };
            if (SendInput(1, inputs, Marshal.SizeOf<Input>()) == 1)
            {
                shiftHeld = true;
                Plugin.Log.Info("[auto] Holding Shift while typing");
            }
            return;
        }

        // In the background: never leave the real Shift down for the app in front.
        ReleaseRealShift();
        if (shiftPosted) return;
        PostKeyDown(VkShift, 0x2A);
        shiftPosted = true;
        Plugin.Log.Info("[auto] Game in the background: holding Shift in the game window while typing");
    }

    public static void ReleaseShift()
    {
        ReleaseRealShift();
        if (!shiftPosted) return;
        shiftPosted = false;
        PostKeyUp(VkShift, 0x2A);
        Plugin.Log.Info("[auto] Released Shift in the game window");
    }

    private static void ReleaseRealShift()
    {
        if (!shiftHeld) return;
        shiftHeld = false;
        var inputs = new[] { KeyInput(VkShift, 0x2A, KeyEventFKeyUp) };
        SendInput(1, inputs, Marshal.SizeOf<Input>());
        Plugin.Log.Info("[auto] Released Shift");
    }

    // Called every frame: never leave the real Shift down for another window.
    public static void ReleaseShiftIfBackground()
    {
        if (shiftHeld && !IsGameForeground()) ReleaseRealShift();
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
        PostKeyDown(vk, scanCode);
        PostKeyUp(vk, scanCode);
    }
}
