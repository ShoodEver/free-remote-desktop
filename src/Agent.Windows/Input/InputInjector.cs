using System.Collections.Concurrent;
using System.Text.Json;
using AvantRD.Agent.Windows.FullControl;
using static AvantRD.Agent.Windows.Input.NativeInput;

namespace AvantRD.Agent.Windows.Input;

// Applies the technician's mouse/keyboard messages (the "input" data channel, see MD\1-Web-System.md).
// x/y are 0..1 of the shared screen area.
// Runs on its own thread, which follows the input desktop: in full control mode (SYSTEM) input also reaches
// UAC prompts, the lock screen and admin windows. In limited mode Windows ignores input to those.
// {t:'cad'} (Ctrl+Alt+Del) is passed to SasRequested - only the service can send it.
// {t:'keys', codes:[...]} = a shortcut from the viewer's commands panel (e.g. MetaLeft + KeyR):
// keys are pressed in order and released in reverse order.
internal sealed class InputInjector : IDisposable
{
    private readonly Rectangle _screen;
    private readonly HashSet<string> _keysDown = [];
    private readonly HashSet<int> _buttonsDown = [];
    private readonly BlockingCollection<string> _queue = new(boundedCapacity: 1000);
    private readonly DesktopFollower _desktop = new();
    private readonly Thread _thread;
    private bool _blockedLogged;

    private const string ReleaseAllMessage = "release";

    public event Action<string>? Log;
    public event Action? SasRequested;

    // screen = the captured area in physical pixels (same as the video).
    public InputInjector(Rectangle screen)
    {
        _screen = screen;
        _thread = new Thread(Run) { IsBackground = true, Name = "InputInjector" };
        _thread.Start();
    }

    // Called from the data channel thread: queued, applied in order on the input thread.
    public void Handle(string json)
    {
        if (!_queue.IsAddingCompleted)
            _queue.TryAdd(json);
    }

    // Lets go of everything still held (viewer closed, connection lost) and stops the input thread.
    public void Dispose()
    {
        try
        {
            _queue.TryAdd(ReleaseAllMessage);
            _queue.CompleteAdding();
        }
        catch (InvalidOperationException)
        {
            return; // already disposed
        }

        if (Thread.CurrentThread != _thread)
            _thread.Join(TimeSpan.FromSeconds(2));
    }

    private void Run()
    {
        foreach (var message in _queue.GetConsumingEnumerable())
        {
            _desktop.Follow();
            if (message == ReleaseAllMessage)
                ReleaseAll();
            else
                Apply(message);
        }
    }

    private void Apply(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var m = doc.RootElement;
            var type = m.GetProperty("t").GetString();

            switch (type)
            {
                case "mm":
                    Report(Send(MoveTo(m)));
                    break;
                case "md":
                    Button(m, down: true);
                    break;
                case "mu":
                    Button(m, down: false);
                    break;
                case "wh":
                    Wheel(m);
                    break;
                case "kd":
                    Keyboard(m.GetProperty("code").GetString(), KeyText(m), down: true);
                    break;
                case "ku":
                    Keyboard(m.GetProperty("code").GetString(), KeyText(m), down: false);
                    break;
                case "cad":
                    SasRequested?.Invoke();
                    break;
                case "keys":
                    Shortcut(m);
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Log?.Invoke("Bad input message: " + ex.Message);
        }
    }

    private void ReleaseAll()
    {
        foreach (var code in _keysDown.ToList())
            Keyboard(code, null, down: false);

        foreach (var button in _buttonsDown.ToList())
            Send(Mouse(ButtonFlag(button, down: false), data: XData(button)));

        _keysDown.Clear();
        _buttonsDown.Clear();
    }

    // ---------- Mouse ----------

    private INPUT MoveTo(JsonElement m)
    {
        var x = Math.Clamp(m.GetProperty("x").GetDouble(), 0, 1);
        var y = Math.Clamp(m.GetProperty("y").GetDouble(), 0, 1);

        // Pixel on the shared screen, then 0..65535 over the whole virtual desktop (all monitors).
        var px = _screen.Left + (int)Math.Round(x * (_screen.Width - 1));
        var py = _screen.Top + (int)Math.Round(y * (_screen.Height - 1));
        var desktop = SystemInformation.VirtualScreen;
        var nx = (int)((px - desktop.Left) * 65535L / Math.Max(1, desktop.Width - 1));
        var ny = (int)((py - desktop.Top) * 65535L / Math.Max(1, desktop.Height - 1));

        return Mouse(MouseMove | MouseAbsolute | MouseVirtualDesk, nx, ny);
    }

    private void Button(JsonElement m, bool down)
    {
        var button = m.GetProperty("b").GetInt32();
        var flag = ButtonFlag(button, down);
        if (flag == 0)
            return;

        // Move first, then press / release at that point.
        Report(Send(MoveTo(m), Mouse(flag, data: XData(button))));

        if (down)
            _buttonsDown.Add(button);
        else
            _buttonsDown.Remove(button);
    }

    // Browser (Chrome / Edge): pixels, about 100 per notch, positive = down / right.
    // Windows: 120 per notch, positive = up / right.
    private void Wheel(JsonElement m)
    {
        var dy = m.GetProperty("dy").GetDouble();
        var dx = m.GetProperty("dx").GetDouble();

        if (dy != 0)
            Report(Send(Mouse(MouseWheel, data: unchecked((uint)-WheelAmount(dy)))));
        if (dx != 0)
            Report(Send(Mouse(MouseHWheel, data: unchecked((uint)WheelAmount(dx)))));
    }

    private static int WheelAmount(double delta) => (int)Math.Round(delta * 1.2);

    private static uint ButtonFlag(int button, bool down) => button switch
    {
        0 => down ? MouseLeftDown : MouseLeftUp,
        1 => down ? MouseMiddleDown : MouseMiddleUp,
        2 => down ? MouseRightDown : MouseRightUp,
        3 or 4 => down ? MouseXDown : MouseXUp,
        _ => 0
    };

    private static uint XData(int button) => button switch
    {
        3 => XButton1,
        4 => XButton2,
        _ => 0
    };

    // ---------- Keyboard ----------

    private void Keyboard(string? code, string? text, bool down)
    {
        if (string.IsNullOrEmpty(code))
            return;

        if (KeyMap.ScanCodes.TryGetValue(code, out var key))
        {
            Report(Send(KeyScan(key.ScanCode, key.Extended, up: !down)));
        }
        else if (KeyMap.VirtualKeys.TryGetValue(code, out var vk))
        {
            Report(Send(KeyVirtual(vk, up: !down)));
        }
        else if (down && text is { Length: 1 })
        {
            // Unknown key that types a character: type the character itself.
            Report(Send(KeyUnicode(text[0], up: false), KeyUnicode(text[0], up: true)));
            return;
        }
        else
        {
            return;
        }

        if (down)
            _keysDown.Add(code);
        else
            _keysDown.Remove(code);
    }

    private void Shortcut(JsonElement m)
    {
        var codes = m.GetProperty("codes").EnumerateArray()
            .Select(code => code.GetString())
            .OfType<string>()
            .Take(5)
            .ToList();

        foreach (var code in codes)
            Keyboard(code, null, down: true);

        for (var i = codes.Count - 1; i >= 0; i--)
            Keyboard(codes[i], null, down: false);
    }

    private static string? KeyText(JsonElement m) =>
        m.TryGetProperty("key", out var key) ? key.GetString() : null;

    private void Report(bool sent)
    {
        if (sent)
        {
            _blockedLogged = false;
        }
        else if (!_blockedLogged)
        {
            _blockedLogged = true;
            Log?.Invoke("Input blocked by Windows (admin window, UAC or lock screen) - needs full control.");
        }
    }
}
