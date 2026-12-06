using System.ComponentModel;
using System.Runtime.InteropServices;

namespace RemoteDeck;

public sealed record ControlMessage(
    string Type, int Dx = 0, int Dy = 0, int Delta = 0,
    string? Button = null, string? State = null, string? Key = null,
    string? Value = null, string? Action = null, int X = 0, int Y = 0,
    string? Display = null, int Generation = 0);

public sealed class WindowsInputService
{
    private readonly object _gate = new();
    private readonly Dictionary<string, uint> _heldButtons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlyDictionary<string, ushort> Keys =
        new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
        {
            ["backspace"] = 0x08, ["tab"] = 0x09, ["enter"] = 0x0D,
            ["escape"] = 0x1B, ["space"] = 0x20, ["pageUp"] = 0x21,
            ["pageDown"] = 0x22, ["end"] = 0x23, ["home"] = 0x24,
            ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27,
            ["down"] = 0x28, ["delete"] = 0x2E
        };
    private static readonly IReadOnlyDictionary<string, ushort> MediaKeys =
        new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
        {
            ["next"] = 0xB0, ["previous"] = 0xB1, ["stop"] = 0xB2,
            ["playPause"] = 0xB3, ["mute"] = 0xAD, ["volumeDown"] = 0xAE,
            ["volumeUp"] = 0xAF
        };

    public void Execute(ControlMessage message, Rectangle? displayBounds = null)
    {
        lock (_gate)
        {
            switch (message.Type)
            {
                case "move": Move(Math.Clamp(message.Dx, -250, 250), Math.Clamp(message.Dy, -250, 250)); break;
                case "screenPointer" when displayBounds is { } bounds: ScreenPointer(message, bounds); break;
                case "click": Click(message.Button ?? "left"); break;
                case "button": SetButton(message.Button ?? "left", message.State ?? "up"); break;
                case "scroll": Scroll(Math.Clamp(message.Delta, -1200, 1200)); break;
                case "key": PressNamedKey(message.Key ?? ""); break;
                case "text": TypeText(message.Value ?? ""); break;
                case "media": PressMediaKey(message.Action ?? ""); break;
                default: throw new InvalidOperationException("Unknown command type.");
            }
        }
    }

    public void ReleaseButtons()
    {
        lock (_gate)
        {
            if (_heldButtons.Count == 0)
                return;

            var releases = _heldButtons.Values.Select(flag => MouseInput(flag)).ToArray();

            try { Send(releases); }
            finally { _heldButtons.Clear(); }
        }
    }

    private static void Move(int dx, int dy) => Send(MouseInput(MOUSEEVENTF_MOVE, dx, dy));
    private void ScreenPointer(ControlMessage message, Rectangle displayBounds)
    {
        if (message.X is < 0 or > 65535 || message.Y is < 0 or > 65535) return;
        var desktop = SystemInformation.VirtualScreen;
        if (desktop.Width <= 0 || desktop.Height <= 0 || !desktop.Contains(displayBounds)) return;
        var target = MapDisplayPoint(displayBounds, desktop, message.X, message.Y);
        Send(MouseInput(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, target.X, target.Y));
        switch (message.Action)
        {
            case "click": Click(message.Button ?? "left"); break;
            case "down": SetButton("left", "down"); break;
            case "up": SetButton("left", "up"); break;
            case "scroll": Scroll(Math.Clamp(message.Delta, -1200, 1200)); break;
        }
    }
    private static Point MapDisplayPoint(Rectangle display, Rectangle desktop, int x, int y)
    {
        var pixelX = display.Left + (int)Math.Round(x / 65535d * (display.Width - 1));
        var pixelY = display.Top + (int)Math.Round(y / 65535d * (display.Height - 1));
        return new Point(
            (int)((pixelX - desktop.Left + .5) * 65536 / desktop.Width),
            (int)((pixelY - desktop.Top + .5) * 65536 / desktop.Height));
    }
    private static void Scroll(int delta) => Send(MouseInput(MOUSEEVENTF_WHEEL, mouseData: unchecked((uint)delta)));
    private static void Click(string button)
    {
        var (down, up) = GetButtonFlags(button, SystemInformation.MouseButtonsSwapped);
        Send(MouseInput(down), MouseInput(up));
    }
    private void SetButton(string button, string state)
    {
        if (state.Equals("down", StringComparison.OrdinalIgnoreCase))
        {
            if (_heldButtons.ContainsKey(button)) return;
            var (down, up) = GetButtonFlags(button, SystemInformation.MouseButtonsSwapped);
            Send(MouseInput(down));
            _heldButtons.Add(button, up);
        }
        else if (_heldButtons.TryGetValue(button, out var up))
        {
            Send(MouseInput(up));
            _heldButtons.Remove(button);
        }
    }
    private static (uint Down, uint Up) GetButtonFlags(string button, bool swapped)
    {
        return button.ToLowerInvariant() switch
        {
            "left" => swapped ? (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP) : (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
            "right" => swapped ? (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP) : (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => throw new InvalidOperationException("Unknown mouse button.")
        };
    }
    private static void PressNamedKey(string name) { if (!Keys.TryGetValue(name, out var key)) throw new InvalidOperationException("Key is not allowed."); PressVirtualKey(key); }
    private static void PressMediaKey(string action) { if (!MediaKeys.TryGetValue(action, out var key)) throw new InvalidOperationException("Media action is not allowed."); PressVirtualKey(key); }
    private static void PressVirtualKey(ushort key) => Send(KeyboardInput(key, 0), KeyboardInput(key, KEYEVENTF_KEYUP));
    private static void TypeText(string text)
    {
        foreach (var character in text[..Math.Min(text.Length, 1000)])
            Send(UnicodeInput(character, KEYEVENTF_UNICODE), UnicodeInput(character, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
    }
    private static INPUT MouseInput(uint flags, int dx = 0, int dy = 0, uint mouseData = 0) => new()
    {
        type = INPUT_MOUSE, Data = new INPUTUNION { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = mouseData, dwFlags = flags } }
    };
    private static INPUT KeyboardInput(ushort key, uint flags) => new()
    {
        type = INPUT_KEYBOARD, Data = new INPUTUNION { ki = new KEYBDINPUT { wVk = key, dwFlags = flags } }
    };
    private static INPUT UnicodeInput(char character, uint flags) => new()
    {
        type = INPUT_KEYBOARD, Data = new INPUTUNION { ki = new KEYBDINPUT { wScan = character, dwFlags = flags } }
    };
    private static void Send(params INPUT[] inputs)
    {
        var sent = NativeSendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1, KEYEVENTF_KEYUP = 2, KEYEVENTF_UNICODE = 4;
    private const uint MOUSEEVENTF_MOVE = 1, MOUSEEVENTF_LEFTDOWN = 2, MOUSEEVENTF_LEFTUP = 4,
        MOUSEEVENTF_RIGHTDOWN = 8, MOUSEEVENTF_RIGHTUP = 16, MOUSEEVENTF_MIDDLEDOWN = 32,
        MOUSEEVENTF_MIDDLEUP = 64, MOUSEEVENTF_WHEEL = 0x800, MOUSEEVENTF_VIRTUALDESK = 0x4000, MOUSEEVENTF_ABSOLUTE = 0x8000;
    [DllImport("user32.dll", EntryPoint = "SendInput", SetLastError = true)]
    private static extern uint NativeSendInput(uint numberOfInputs, INPUT[] inputs, int sizeOfInput);
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public INPUTUNION Data; }
    [StructLayout(LayoutKind.Explicit)] private struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public UIntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public UIntPtr dwExtraInfo; }
}
