using System.Runtime.InteropServices;

namespace AvantRD.Agent.Windows.Video;

// Minimal Media Foundation interop for the H.264 encoder (no extra packages).
// Vtable order and GUIDs match the Windows SDK headers. Unused methods are
// placeholders that only keep the slot order - they are never called.
// Note: in COM interfaces .NET passes arrays as SAFEARRAY by default, so every array
// parameter here must say LPArray (a plain C pointer), or be passed by ref.

[StructLayout(LayoutKind.Sequential)]
internal struct MftOutputDataBuffer
{
    public uint StreamId;
    public IntPtr Sample;  // IMFSample*
    public uint Status;
    public IntPtr Events;  // IMFCollection*
}

[StructLayout(LayoutKind.Sequential)]
internal struct MftOutputStreamInfo
{
    public uint Flags;
    public uint Size;
    public uint Alignment;
}

[ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFMediaType
{
    // IMFAttributes
    void GetItem();
    void GetItemType();
    void CompareItem();
    void Compare();
    [PreserveSig] int GetUINT32(in Guid key, out uint value);
    void GetUINT64();
    void GetDouble();
    void GetGUID();
    void GetStringLength();
    void GetString();
    void GetAllocatedString();
    [PreserveSig] int GetBlobSize(in Guid key, out uint size);
    [PreserveSig] int GetBlob(in Guid key, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] buffer, uint bufferSize, out uint blobSize);
    void GetAllocatedBlob();
    void GetUnknown();
    void SetItem();
    void DeleteItem();
    void DeleteAllItems();
    [PreserveSig] int SetUINT32(in Guid key, uint value);
    [PreserveSig] int SetUINT64(in Guid key, ulong value);
    void SetDouble();
    [PreserveSig] int SetGUID(in Guid key, in Guid value);
    void SetString();
    void SetBlob();
    void SetUnknown();
    void LockStore();
    void UnlockStore();
    void GetCount();
    void GetItemByIndex();
    void CopyAllItems();
    // IMFMediaType
    void GetMajorType();
    void IsCompressedFormat();
    void IsEqual();
    void GetRepresentation();
    void FreeRepresentation();
}

[ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFSample
{
    // IMFAttributes
    void GetItem();
    void GetItemType();
    void CompareItem();
    void Compare();
    [PreserveSig] int GetUINT32(in Guid key, out uint value);
    void GetUINT64();
    void GetDouble();
    void GetGUID();
    void GetStringLength();
    void GetString();
    void GetAllocatedString();
    void GetBlobSize();
    void GetBlob();
    void GetAllocatedBlob();
    void GetUnknown();
    void SetItem();
    void DeleteItem();
    void DeleteAllItems();
    void SetUINT32();
    void SetUINT64();
    void SetDouble();
    void SetGUID();
    void SetString();
    void SetBlob();
    void SetUnknown();
    void LockStore();
    void UnlockStore();
    void GetCount();
    void GetItemByIndex();
    void CopyAllItems();
    // IMFSample
    void GetSampleFlags();
    void SetSampleFlags();
    void GetSampleTime();
    [PreserveSig] int SetSampleTime(long time);
    void GetSampleDuration();
    [PreserveSig] int SetSampleDuration(long duration);
    void GetBufferCount();
    void GetBufferByIndex();
    [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
    [PreserveSig] int AddBuffer(IMFMediaBuffer buffer);
    void RemoveBufferByIndex();
    void RemoveAllBuffers();
    void GetTotalLength();
    void CopyToBuffer();
}

[ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFMediaBuffer
{
    [PreserveSig] int Lock(out IntPtr buffer, out uint maxLength, out uint currentLength);
    [PreserveSig] int Unlock();
    [PreserveSig] int GetCurrentLength(out uint length);
    [PreserveSig] int SetCurrentLength(uint length);
    [PreserveSig] int GetMaxLength(out uint length);
}

[ComImport, Guid("bf94c121-5b05-4e6f-8000-ba598961414d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFTransform
{
    void GetStreamLimits();
    void GetStreamCount();
    void GetStreamIDs();
    void GetInputStreamInfo();
    [PreserveSig] int GetOutputStreamInfo(uint streamId, out MftOutputStreamInfo info);
    void GetAttributes();
    void GetInputStreamAttributes();
    void GetOutputStreamAttributes();
    void DeleteInputStream();
    void AddInputStreams();
    void GetInputAvailableType();
    [PreserveSig] int GetOutputAvailableType(uint streamId, uint index, out IMFMediaType type);
    [PreserveSig] int SetInputType(uint streamId, IMFMediaType type, uint flags);
    [PreserveSig] int SetOutputType(uint streamId, IMFMediaType type, uint flags);
    void GetInputCurrentType();
    [PreserveSig] int GetOutputCurrentType(uint streamId, out IMFMediaType type);
    void GetInputStatus();
    void GetOutputStatus();
    void SetOutputBounds();
    void ProcessEvent();
    [PreserveSig] int ProcessMessage(uint message, nuint param);
    [PreserveSig] int ProcessInput(uint streamId, IMFSample sample, uint flags);
    // One output stream: count = 1 and a single buffer passed by ref.
    [PreserveSig] int ProcessOutput(uint flags, uint count, ref MftOutputDataBuffer buffer, out uint status);
}

[ComImport, Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICodecAPI
{
    [PreserveSig] int IsSupported(in Guid api);
    void IsModifiable();
    void GetParameterRange();
    void GetParameterValues();
    void GetDefaultValue();
    void GetValue();
    [PreserveSig] int SetValue(in Guid api, [In, MarshalAs(UnmanagedType.Struct)] ref object value);
    void RegisterForEvent();
    void UnregisterForEvent();
    void SetAllDefaults();
    void SetValueWithNotify();
    void SetAllDefaultsWithNotify();
    void GetAllSettings();
    void SetAllSettings();
    void SetAllSettingsWithNotify();
}

internal static class MF
{
    private const uint Version = 0x00020070; // MF_VERSION
    private const uint StartupLite = 1;      // MFSTARTUP_LITE (no sockets)

    public const int E_NeedMoreInput = unchecked((int)0xC00D6D72);  // MF_E_TRANSFORM_NEED_MORE_INPUT
    public const int E_StreamChange = unchecked((int)0xC00D6D61);   // MF_E_TRANSFORM_STREAM_CHANGE

    public const uint MessageBeginStreaming = 0x10000000;  // MFT_MESSAGE_NOTIFY_BEGIN_STREAMING
    public const uint MessageStartOfStream = 0x10000003;   // MFT_MESSAGE_NOTIFY_START_OF_STREAM
    public const uint OutputProvidesSamples = 0x100;       // MFT_OUTPUT_STREAM_PROVIDES_SAMPLES
    public const uint OutputCanProvideSamples = 0x200;     // MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES

    public const uint InterlaceProgressive = 2;            // MFVideoInterlace_Progressive
    public const uint H264ProfileBase = 66;                // eAVEncH264VProfile_Base
    public const uint RateControlCbr = 0;                  // eAVEncCommonRateControlMode_CBR

    public static readonly Guid CLSID_MSH264EncoderMFT = new("6ca50344-051a-4ded-9779-a43305165e35");

    public static readonly Guid MediaTypeVideo = new("73646976-0000-0010-8000-00aa00389b71");
    public static readonly Guid VideoFormatH264 = new("34363248-0000-0010-8000-00aa00389b71");
    public static readonly Guid VideoFormatNV12 = new("3231564e-0000-0010-8000-00aa00389b71");

    public static readonly Guid MT_MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid MT_Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid MT_FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid MT_FrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    public static readonly Guid MT_AvgBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    public static readonly Guid MT_InterlaceMode = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    public static readonly Guid MT_PixelAspectRatio = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    public static readonly Guid MT_Mpeg2Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    public static readonly Guid MT_MpegSequenceHeader = new("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
    public static readonly Guid SampleCleanPoint = new("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");

    public static readonly Guid CodecRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid CodecMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid CodecGopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid CodecLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid CodecForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateMediaType(out IMFMediaType type);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateSample(out IMFSample sample);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateMemoryBuffer(uint maxLength, out IMFMediaBuffer buffer);

    public static void Startup() => Check(MFStartup(Version, StartupLite));

    public static void Shutdown() => MFShutdown();

    public static void Check(int hr)
    {
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr);
    }

    // Two 32-bit values packed into one UINT64 (frame size, frame rate, aspect ratio).
    public static ulong Pack(uint high, uint low) => ((ulong)high << 32) | low;

    public static void Release(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
            Marshal.ReleaseComObject(comObject);
    }
}
