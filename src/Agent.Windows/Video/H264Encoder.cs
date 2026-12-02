using System.Runtime.InteropServices;

namespace AvantRD.Agent.Windows.Video;

// Windows' built-in H.264 encoder (Media Foundation, "Microsoft H264 Video Encoder MFT").
// Prototype: software encoder (synchronous). The GPU (hardware) encoder comes after the prototype works.
// Input: NV12 frames. Output: Annex B access units (what SIPSorcery's H.264 packetiser expects).
// Must be created, used and disposed on the same thread.
internal sealed class H264Encoder : IDisposable
{
    private readonly IMFTransform _mft;
    private readonly ICodecAPI? _codec;
    private readonly int _frameBytes;
    private readonly bool _mftProvidesSamples;
    private readonly uint _outputBufferSize;
    private byte[]? _sequenceHeader; // read only when a key frame comes without SPS/PPS
    private IMFSample? _outSample;
    private IMFMediaBuffer? _outBuffer;
    private bool _disposed;
    private int _traceCount; // first frames are traced to the log file

    public int Width { get; }
    public int Height { get; }

    public H264Encoder(int width, int height, int fps, int bitrate)
    {
        if (width % 2 != 0 || height % 2 != 0)
            throw new ArgumentException("Width and height must be even.");

        Width = width;
        Height = height;
        _frameBytes = width * height * 3 / 2;

        MF.Startup();
        try
        {
            var type = Type.GetTypeFromCLSID(MF.CLSID_MSH264EncoderMFT, throwOnError: true)!;
            _mft = (IMFTransform)Activator.CreateInstance(type)!;
            _codec = _mft as ICodecAPI;
            AgentLog.Write("Encoder: MFT created. ICodecAPI: " + (_codec is not null));

            // Encoder settings - set before the media types.
            SetCodecValue(MF.CodecRateControlMode, MF.RateControlCbr);
            SetCodecValue(MF.CodecMeanBitRate, (uint)bitrate);
            SetCodecValue(MF.CodecGopSize, (uint)(fps * 10)); // key frame at least every 10 s
            SetCodecValue(MF.CodecLowLatencyMode, true);
            AgentLog.Write("Encoder: settings applied.");

            // Output type must be set before the input type.
            MF.Check(MF.MFCreateMediaType(out var output));
            try
            {
                MF.Check(output.SetGUID(MF.MT_MajorType, MF.MediaTypeVideo));
                MF.Check(output.SetGUID(MF.MT_Subtype, MF.VideoFormatH264));
                MF.Check(output.SetUINT32(MF.MT_AvgBitrate, (uint)bitrate));
                MF.Check(output.SetUINT64(MF.MT_FrameSize, MF.Pack((uint)width, (uint)height)));
                MF.Check(output.SetUINT64(MF.MT_FrameRate, MF.Pack((uint)fps, 1)));
                MF.Check(output.SetUINT64(MF.MT_PixelAspectRatio, MF.Pack(1, 1)));
                MF.Check(output.SetUINT32(MF.MT_InterlaceMode, MF.InterlaceProgressive));
                MF.Check(output.SetUINT32(MF.MT_Mpeg2Profile, MF.H264ProfileBase));
                MF.Check(_mft.SetOutputType(0, output, 0));
                AgentLog.Write("Encoder: output type set.");
            }
            finally
            {
                MF.Release(output);
            }

            MF.Check(MF.MFCreateMediaType(out var input));
            try
            {
                MF.Check(input.SetGUID(MF.MT_MajorType, MF.MediaTypeVideo));
                MF.Check(input.SetGUID(MF.MT_Subtype, MF.VideoFormatNV12));
                MF.Check(input.SetUINT64(MF.MT_FrameSize, MF.Pack((uint)width, (uint)height)));
                MF.Check(input.SetUINT64(MF.MT_FrameRate, MF.Pack((uint)fps, 1)));
                MF.Check(input.SetUINT64(MF.MT_PixelAspectRatio, MF.Pack(1, 1)));
                MF.Check(input.SetUINT32(MF.MT_InterlaceMode, MF.InterlaceProgressive));
                MF.Check(_mft.SetInputType(0, input, 0));
                AgentLog.Write("Encoder: input type set.");
            }
            finally
            {
                MF.Release(input);
            }

            MF.Check(_mft.GetOutputStreamInfo(0, out var info));
            AgentLog.Write($"Encoder: output stream flags 0x{info.Flags:X}, size {info.Size}.");
            _mftProvidesSamples = (info.Flags & (MF.OutputProvidesSamples | MF.OutputCanProvideSamples)) != 0;
            _outputBufferSize = info.Size > 0 ? info.Size : (uint)_frameBytes;

            MF.Check(_mft.ProcessMessage(MF.MessageBeginStreaming, 0));
            MF.Check(_mft.ProcessMessage(MF.MessageStartOfStream, 0));
            AgentLog.Write("Encoder: streaming started.");
        }
        catch
        {
            MF.Release(_mft); // _codec is the same COM object
            MF.Shutdown();
            throw;
        }
    }

    // Asks for a key frame on the next Encode. False = not supported (caller recreates the encoder).
    public bool ForceKeyFrame() => SetCodecValue(MF.CodecForceKeyFrame, 1u);

    // writeNv12 fills the frame buffer (Width * Height * 3 / 2 bytes).
    // onFrame gets each encoded access unit and whether it is a key frame.
    public void Encode(Action<IntPtr> writeNv12, long time100ns, long duration100ns, Action<byte[], bool> onFrame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        MF.Check(MF.MFCreateMemoryBuffer((uint)_frameBytes, out var buffer));
        IMFSample? sample = null;
        try
        {
            MF.Check(buffer.Lock(out var data, out _, out _));
            try
            {
                writeNv12(data);
            }
            finally
            {
                buffer.Unlock();
            }

            MF.Check(buffer.SetCurrentLength((uint)_frameBytes));
            MF.Check(MF.MFCreateSample(out sample));
            MF.Check(sample.AddBuffer(buffer));
            MF.Check(sample.SetSampleTime(time100ns));
            MF.Check(sample.SetSampleDuration(duration100ns));
            var inputHr = _mft.ProcessInput(0, sample, 0);
            if (_traceCount < 3) AgentLog.Write($"Encoder: ProcessInput 0x{inputHr:X8}.");
            MF.Check(inputHr);
        }
        finally
        {
            MF.Release(sample);
            MF.Release(buffer);
        }

        Drain(onFrame);
        _traceCount++;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        MF.Release(_outBuffer);
        MF.Release(_outSample);
        MF.Release(_mft); // _codec is the same COM object
        MF.Shutdown();
    }

    private void Drain(Action<byte[], bool> onFrame)
    {
        while (true)
        {
            var output = new MftOutputDataBuffer();
            var ourSamplePtr = IntPtr.Zero;

            if (!_mftProvidesSamples)
            {
                EnsureOutputSample();
                MF.Check(_outBuffer!.SetCurrentLength(0));
                ourSamplePtr = GetSamplePointer(_outSample!);
                output.Sample = ourSamplePtr;
            }

            int hr;
            try
            {
                hr = _mft.ProcessOutput(0, 1, ref output, out _);
                if (_traceCount < 3) AgentLog.Write($"Encoder: ProcessOutput 0x{hr:X8}.");
            }
            finally
            {
                if (output.Events != IntPtr.Zero)
                    Marshal.Release(output.Events);
                if (ourSamplePtr != IntPtr.Zero)
                    Marshal.Release(ourSamplePtr);
            }

            if (hr == MF.E_NeedMoreInput)
                return;

            if (hr == MF.E_StreamChange)
            {
                ResetOutputType();
                continue;
            }

            MF.Check(hr);

            if (_mftProvidesSamples)
            {
                if (output.Sample == IntPtr.Zero)
                    continue;

                var produced = (IMFSample)Marshal.GetObjectForIUnknown(output.Sample);
                Marshal.Release(output.Sample);
                try
                {
                    Deliver(produced, onFrame);
                }
                finally
                {
                    MF.Release(produced);
                }
            }
            else
            {
                Deliver(_outSample!, onFrame);
            }
        }
    }

    private void Deliver(IMFSample sample, Action<byte[], bool> onFrame)
    {
        var isKey = sample.GetUINT32(MF.SampleCleanPoint, out var cleanPoint) >= 0 && cleanPoint != 0;

        MF.Check(sample.ConvertToContiguousBuffer(out var buffer));
        byte[] bytes;
        try
        {
            MF.Check(buffer.Lock(out var data, out _, out var length));
            try
            {
                bytes = new byte[length];
                Marshal.Copy(data, bytes, 0, (int)length);
            }
            finally
            {
                buffer.Unlock();
            }
        }
        finally
        {
            // Drops only the reference this call added (our kept output buffer stays valid).
            MF.Release(buffer);
        }

        if (bytes.Length == 0)
            return;

        // A key frame must start with SPS/PPS so a newly joined viewer can decode it.
        if (isKey)
        {
            var hasSps = AnnexB.HasSps(bytes);
            if (_traceCount < 3) AgentLog.Write("Encoder: key frame, SPS inside: " + hasSps);
            if (!hasSps)
            {
                _sequenceHeader ??= ReadSequenceHeader();
                if (_sequenceHeader.Length > 0)
                    bytes = [.. _sequenceHeader, .. bytes];
            }
        }

        onFrame(bytes, isKey);
    }

    // Raw IMFSample* for ProcessOutput (caller releases it).
    private static IntPtr GetSamplePointer(IMFSample sample)
    {
        var unknown = Marshal.GetIUnknownForObject(sample);
        try
        {
            var iid = typeof(IMFSample).GUID;
            MF.Check(Marshal.QueryInterface(unknown, iid, out var pointer));
            return pointer;
        }
        finally
        {
            Marshal.Release(unknown);
        }
    }

    private void EnsureOutputSample()
    {
        if (_outSample is not null)
            return;

        MF.Check(MF.MFCreateMemoryBuffer(_outputBufferSize, out var buffer));
        MF.Check(MF.MFCreateSample(out var sample));
        MF.Check(sample.AddBuffer(buffer));
        _outBuffer = buffer;
        _outSample = sample;
    }

    private void ResetOutputType()
    {
        MF.Check(_mft.GetOutputAvailableType(0, 0, out var type));
        try
        {
            MF.Check(_mft.SetOutputType(0, type, 0));
        }
        finally
        {
            MF.Release(type);
        }

        _sequenceHeader = null;
    }

    // SPS/PPS from the output type, used only if it is in Annex B form (start codes).
    private byte[] ReadSequenceHeader()
    {
        AgentLog.Write("Encoder: reading sequence header.");
        var hr = _mft.GetOutputCurrentType(0, out var type);
        AgentLog.Write($"Encoder: GetOutputCurrentType 0x{hr:X8}.");
        if (hr < 0)
            return [];

        try
        {
            hr = type.GetBlobSize(MF.MT_MpegSequenceHeader, out var size);
            AgentLog.Write($"Encoder: GetBlobSize 0x{hr:X8}, {size} bytes.");
            if (hr < 0 || size == 0)
                return [];

            var blob = new byte[size];
            hr = type.GetBlob(MF.MT_MpegSequenceHeader, blob, size, out _);
            AgentLog.Write($"Encoder: GetBlob 0x{hr:X8}.");
            if (hr < 0)
                return [];

            return AnnexB.StartsWithStartCode(blob) ? blob : [];
        }
        finally
        {
            MF.Release(type);
        }
    }

    private bool SetCodecValue(Guid api, object value)
    {
        if (_codec is null)
            return false;

        try
        {
            return _codec.SetValue(api, ref value) >= 0;
        }
        catch
        {
            return false;
        }
    }
}

internal static class AnnexB
{
    public static bool StartsWithStartCode(ReadOnlySpan<byte> data) =>
        (data.Length >= 3 && data[0] == 0 && data[1] == 0 && data[2] == 1) ||
        (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 1);

    // True if the access unit contains an SPS NAL (type 7).
    public static bool HasSps(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                if ((data[i + 3] & 0x1F) == 7)
                    return true;
                i += 2;
            }
        }

        return false;
    }
}
