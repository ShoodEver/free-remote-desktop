using System.ComponentModel;
using System.Diagnostics;
using AvantRD.Agent.Windows.FullControl;

namespace AvantRD.Agent.Windows.Video;

// Capture -> NV12 -> H.264 loop on its own thread.
// The thread follows the input desktop: in full control mode (SYSTEM) it also captures UAC prompts and the lock screen.
// onFrame gets (RTP duration in 90 kHz units, Annex B access unit).
internal sealed class ScreenStreamer : IDisposable
{
    public const int Fps = 15;
    public const int Bitrate = 4_000_000; // 4 Mbps

    private const int RtpClockRate = 90000;

    private readonly Action<uint, byte[]> _onFrame;
    private readonly Action<string> _log;
    private readonly Thread _thread;
    private volatile bool _stop;
    private volatile bool _keyFrameRequested;
    private long _lastFrameTicks = -1;

    public ScreenStreamer(Action<uint, byte[]> onFrame, Action<string> log)
    {
        _onFrame = onFrame;
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "ScreenStreamer" };
    }

    public void Start() => _thread.Start();

    // New viewer or lost video: next frame is a key frame.
    public void RequestKeyFrame() => _keyFrameRequested = true;

    public void Dispose()
    {
        _stop = true;
        if (_thread.IsAlive && Thread.CurrentThread != _thread)
            _thread.Join(TimeSpan.FromSeconds(3));
    }

    private void Run()
    {
        GdiScreenCapture? capture = null;
        H264Encoder? encoder = null;
        try
        {
            AgentLog.Write("Streamer: thread started.");
            var desktop = new DesktopFollower();
            desktop.Follow(); // before anything else on this thread (no windows allowed)
            capture = new GdiScreenCapture(Screen.PrimaryScreen!);
            AgentLog.Write($"Streamer: capture ready {capture.Width}x{capture.Height}.");
            encoder = new H264Encoder(capture.Width, capture.Height, Fps, Bitrate);
            _log($"Streaming {capture.Width}x{capture.Height}, {Fps} fps, {Bitrate / 1_000_000} Mbps.");

            var frameTicks = TimeSpan.TicksPerSecond / Fps;
            var clock = Stopwatch.StartNew();
            var secureDesktopLogged = false;
            var frameNumber = 0;

            while (!_stop)
            {
                var started = clock.Elapsed;
                frameNumber++;
                var trace = frameNumber <= 3;

                if (desktop.Follow())
                    _log(DesktopFollower.IsSecure(desktop.Name)
                        ? "Screen: secure desktop (admin prompt or lock screen)."
                        : "Screen: normal desktop.");

                if (_keyFrameRequested)
                {
                    _keyFrameRequested = false;
                    if (!encoder.ForceKeyFrame())
                    {
                        // Encoder can't force a key frame: a new encoder starts with one.
                        encoder.Dispose();
                        encoder = new H264Encoder(capture.Width, capture.Height, Fps, Bitrate);
                    }
                }

                try
                {
                    var current = encoder;
                    var width = capture.Width;
                    var height = capture.Height;
                    if (trace) AgentLog.Write($"Frame {frameNumber}: capturing.");
                    capture.Capture((pixels, stride) =>
                    {
                        if (trace) AgentLog.Write($"Frame {frameNumber}: captured, stride {stride}. Encoding.");
                        current.Encode(
                            nv12 =>
                            {
                                Nv12Converter.FromBgrx(pixels, stride, nv12, width, height);
                                if (trace) AgentLog.Write($"Frame {frameNumber}: converted to NV12.");
                            },
                            started.Ticks,
                            frameTicks,
                            (frame, key) =>
                            {
                                if (trace) AgentLog.Write($"Frame {frameNumber}: encoded {frame.Length} bytes, key {key}. Sending.");
                                Emit(frame);
                                if (trace) AgentLog.Write($"Frame {frameNumber}: sent.");
                            });
                    });
                    if (trace) AgentLog.Write($"Frame {frameNumber}: done.");
                    secureDesktopLogged = false;
                }
                catch (Win32Exception)
                {
                    // Lock screen / UAC prompt in limited mode: Windows does not let a normal app read it.
                    if (!secureDesktopLogged)
                    {
                        _log("Screen not available (lock screen or admin prompt) - needs full control.");
                        secureDesktopLogged = true;
                    }
                }

                var wait = TimeSpan.FromTicks(frameTicks) - (clock.Elapsed - started);
                if (wait > TimeSpan.Zero)
                    Thread.Sleep(wait);
            }
        }
        catch (Exception ex)
        {
            _log("Streaming stopped: " + ex.Message);
        }
        finally
        {
            encoder?.Dispose();
            capture?.Dispose();
        }
    }

    private void Emit(byte[] frame)
    {
        var now = Stopwatch.GetTimestamp();
        uint duration;
        if (_lastFrameTicks < 0)
            duration = RtpClockRate / Fps;
        else
            duration = (uint)Math.Max(1, (now - _lastFrameTicks) * RtpClockRate / Stopwatch.Frequency);

        _lastFrameTicks = now;
        _onFrame(duration, frame);
    }
}
