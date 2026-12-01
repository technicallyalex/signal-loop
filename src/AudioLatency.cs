using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

internal static class AudioDevices
{
    internal const int SampleRate = 48000;
    internal const uint EventCallback = 0x00040000;
    internal const int BufferNotAligned = unchecked((int)0x88890019);

    internal enum PlaybackMode { Standard, MinimumShared, Exclusive }

    internal struct RenderFormat
    {
        internal int Rate, Channels, Bits, ValidBits, Block, PeriodFrames;
        internal bool Float;

        internal static RenderFormat Read(IntPtr pointer)
        {
            int encoding = Marshal.ReadInt16(pointer);
            bool extended = encoding == unchecked((short)0xFFFE) && Marshal.ReadInt16(pointer, 16) >= 22;
            if (extended)
                encoding = Marshal.ReadInt32(pointer, 24);
            var format = new RenderFormat {
                Rate = Marshal.ReadInt32(pointer, 4), Channels = Marshal.ReadInt16(pointer, 2),
                Bits = Marshal.ReadInt16(pointer, 14), Block = Marshal.ReadInt16(pointer, 12),
                Float = encoding == 3
            };
            int valid = extended ? Marshal.ReadInt16(pointer, 18) : format.Bits;
            format.ValidBits = valid > 0 && valid <= format.Bits ? valid : format.Bits;
            if ((encoding != 1 && encoding != 3) || format.Rate <= 0 || format.Channels <= 0 ||
                (format.Float ? format.Bits != 32 : format.Bits != 16 && format.Bits != 24 && format.Bits != 32) ||
                format.Block != format.Channels * (format.Bits / 8))
                throw new InvalidOperationException("This playback mode doesn’t support the device’s audio format. Try Standard (shared).");
            return format;
        }
    }

    internal sealed class PathMetrics
    {
        public StreamMetrics playback { get; set; }
        public StreamMetrics capture { get; set; }
    }

    internal sealed class StreamMetrics
    {
        public FormatMetrics format { get; set; }
        public FormatMetrics engineFormat { get; set; }
        public uint bufferFrames { get; set; }
        public double bufferMs { get; set; }
        public double? periodMs { get; set; }
    }

    internal sealed class FormatMetrics
    {
        public int rateHz { get; set; }
        public int bitDepth { get; set; }
        public int containerBits { get; set; }
        public string encoding { get; set; }
        public int channels { get; set; }
    }

    internal sealed class Endpoint
    {
        public string id { get; set; }
        public string name { get; set; }
    }

    internal static List<Endpoint> List(bool capture)
    {
        var result = new List<Endpoint>();
        var enumerator = (IDeviceEnumerator)new DeviceEnumerator();
        IDeviceCollection collection = null;
        try
        {
            enumerator.EnumAudioEndpoints(capture ? 1 : 0, 1, out collection);
            uint count;
            collection.GetCount(out count);
            for (uint i = 0; i < count; i++)
            {
                IDevice device;
                collection.Item(i, out device);
                try
                {
                    string id;
                    device.GetId(out id);
                    result.Add(new Endpoint { id = id, name = FriendlyName(device) });
                }
                finally { Release(device); }
            }
        }
        finally { Release(collection); Release(enumerator); }

        result.Sort((left, right) => StringComparer.CurrentCultureIgnoreCase.Compare(left.name, right.name));
        return result;
    }

    internal static string DefaultId(bool capture)
    {
        var enumerator = (IDeviceEnumerator)new DeviceEnumerator();
        IDevice device = null;
        try
        {
            enumerator.GetDefaultAudioEndpoint(capture ? 1 : 0, 1, out device);
            string id;
            device.GetId(out id);
            return id;
        }
        catch (COMException) { return null; }
        finally { Release(device); Release(enumerator); }
    }

    internal static string DescribeError(Exception error)
    {
        switch (unchecked((uint)error.HResult))
        {
            case 0x8889000A:
                return "This output is in use. Pause audio in other apps or choose Standard (shared).";
            case 0x8889000E:
                return "Windows has turned off exclusive playback for this output. Choose a shared mode.";
            case 0x88890028:
                return "Another app is keeping the audio buffer open. Pause its audio and try again, or choose Standard (shared).";
        }
        if (error is COMException || error is ArgumentException || error is UnauthorizedAccessException)
            return "Windows couldn’t open the audio devices. Check the connections and microphone access. Error 0x" +
                error.HResult.ToString("X8") + ".";
        return error.Message;
    }

    internal static T Service<T>(IAudioClient client) where T : class
    {
        Guid iid = typeof(T).GUID;
        object service;
        client.GetService(ref iid, out service);
        return (T)service;
    }

    internal static IAudioClient Open(string id, bool capture, PlaybackMode mode, out RenderFormat renderFormat)
    {
        var enumerator = (IDeviceEnumerator)new DeviceEnumerator();
        IDevice device = null;
        IAudioClient client = null;
        IntPtr formatPointer = IntPtr.Zero;
        try
        {
            enumerator.GetDevice(id, out device);
            client = Activate(device);
            if (capture || mode == PlaybackMode.Standard)
            {
                formatPointer = CreatePcm16(SampleRate, capture ? 1 : 2);
                renderFormat = RenderFormat.Read(formatPointer);
                const uint convert = 0x80000000u | 0x08000000u | 0x00080000u;
                client.Initialize(0, convert, 200000, 0, formatPointer, IntPtr.Zero);
            }
            else if (mode == PlaybackMode.MinimumShared)
            {
                var modern = client as IAudioClient3;
                if (modern == null)
                    throw new InvalidOperationException("This output doesn’t support Low latency (shared). Choose Standard (shared).");
                client.GetMixFormat(out formatPointer);
                renderFormat = RenderFormat.Read(formatPointer);
                uint normal, fundamental, minimum, maximum;
                modern.GetSharedModeEnginePeriod(formatPointer, out normal, out fundamental, out minimum, out maximum);
                modern.InitializeSharedAudioStream(EventCallback, minimum, formatPointer, IntPtr.Zero);

                IntPtr current = IntPtr.Zero;
                try
                {
                    uint actual;
                    modern.GetCurrentSharedModeEnginePeriod(out current, out actual);
                    if (actual > minimum)
                        throw new InvalidOperationException("This output is using a longer audio buffer. Pause other audio and try again.");
                    renderFormat.PeriodFrames = checked((int)actual);
                }
                finally { Marshal.FreeCoTaskMem(current); }
            }
            else
            {
                formatPointer = ExclusiveFormat(client);
                renderFormat = RenderFormat.Read(formatPointer);
                long normal, minimum;
                client.GetDevicePeriod(out normal, out minimum);
                try { client.Initialize(1, EventCallback, minimum, minimum, formatPointer, IntPtr.Zero); }
                catch (COMException ex)
                {
                    if (ex.ErrorCode != BufferNotAligned) throw;
                    uint alignedFrames;
                    client.GetBufferSize(out alignedFrames);
                    long alignedPeriod = (long)Math.Round(alignedFrames * 10000000.0 / renderFormat.Rate);
                    Release(client);
                    client = null;
                    client = Activate(device);
                    client.Initialize(1, EventCallback, alignedPeriod, alignedPeriod, formatPointer, IntPtr.Zero);
                }
            }
            var opened = client;
            client = null;
            return opened;
        }
        finally
        {
            Marshal.FreeCoTaskMem(formatPointer);
            Release(client);
            Release(device);
            Release(enumerator);
        }
    }

    internal static StreamMetrics Describe(IAudioClient client, RenderFormat format, uint frames, bool exclusive)
    {
        var result = new StreamMetrics {
            format = DescribeFormat(format),
            bufferFrames = frames, bufferMs = frames * 1000.0 / format.Rate
        };
        if (exclusive)
        {
            // Event-driven exclusive playback services one whole buffer per device period.
            result.periodMs = result.bufferMs;
            return result;
        }
        var modern = client as IAudioClient3;
        if (modern == null) return result;

        IntPtr engineFormat = IntPtr.Zero;
        try
        {
            uint period;
            modern.GetCurrentSharedModeEnginePeriod(out engineFormat, out period);
            int engineRate = engineFormat == IntPtr.Zero ? 0 : Marshal.ReadInt32(engineFormat, 4);
            if (engineRate > 0)
            {
                if (period > 0) result.periodMs = period * 1000.0 / engineRate;
                result.engineFormat = DescribeFormat(RenderFormat.Read(engineFormat));
            }
        }
        catch (COMException)
        {
            // Some endpoints do not expose shared engine timing. Keep the measured stream format.
        }
        catch (InvalidOperationException)
        {
            // The period can still be shown if the engine uses a different encoding.
        }
        finally { Marshal.FreeCoTaskMem(engineFormat); }
        return result;
    }

    private static FormatMetrics DescribeFormat(RenderFormat format)
    {
        return new FormatMetrics {
            rateHz = format.Rate, bitDepth = format.ValidBits, containerBits = format.Bits,
            channels = format.Channels, encoding = format.Float ? "Float" : "PCM"
        };
    }

    private static IAudioClient Activate(IDevice device)
    {
        Guid iid = typeof(IAudioClient).GUID;
        object activated;
        device.Activate(ref iid, 23, IntPtr.Zero, out activated);
        return (IAudioClient)activated;
    }

    private static IntPtr CreatePcm16(int rate, int channels)
    {
        var format = new WaveFormat {
            Tag = 1, Channels = (ushort)channels, Rate = rate, Bits = 16,
            Block = (ushort)(channels * 2), BytesPerSecond = rate * channels * 2
        };
        IntPtr pointer = Marshal.AllocCoTaskMem(Marshal.SizeOf(typeof(WaveFormat)));
        Marshal.StructureToPtr(format, pointer, false);
        return pointer;
    }

    private static IntPtr ExclusiveFormat(IAudioClient client)
    {
        IntPtr native;
        client.GetMixFormat(out native);
        if (client.IsFormatSupported(1, native, IntPtr.Zero) == 0)
            return native;
        Marshal.FreeCoTaskMem(native);

        foreach (int rate in new[] { SampleRate, 44100, 96000 })
        {
            foreach (int channels in new[] { 2, 1 })
            {
                IntPtr pcm = CreatePcm16(rate, channels);
                if (client.IsFormatSupported(1, pcm, IntPtr.Zero) == 0)
                    return pcm;
                Marshal.FreeCoTaskMem(pcm);
            }
        }
        throw new InvalidOperationException("This output doesn’t support the test sound in exclusive mode. Choose a shared mode.");
    }

    private static string FriendlyName(IDevice device)
    {
        IPropertyStore store;
        device.OpenPropertyStore(0, out store);
        try
        {
            var key = new PropertyKey { Format = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Id = 14 };
            PropertyValue value = new PropertyValue();
            try
            {
                store.GetValue(ref key, out value);
                if (value.Type == 31 && value.Pointer != IntPtr.Zero)
                    return Marshal.PtrToStringUni(value.Pointer);
                return "Audio device";
            }
            finally { PropVariantClear(ref value); }
        }
        finally { Release(store); }
    }

    internal static void Release(object obj)
    {
        if (obj != null) Marshal.ReleaseComObject(obj);
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropertyValue value);

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort Tag, Channels;
        public int Rate, BytesPerSecond;
        public ushort Block, Bits, ExtraBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid Format; public uint Id; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyValue
    {
        public ushort Type, Reserved1, Reserved2, Reserved3;
        public IntPtr Pointer, SecondWord;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class DeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, int stateMask, out IDeviceCollection devices);
        void GetDefaultAudioEndpoint(int dataFlow, int role, out IDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out IDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        void Activate(ref Guid iid, int context, IntPtr activationParameters,
            [MarshalAs(UnmanagedType.IUnknown)] out object result);
        void OpenPropertyStore(int mode, out IPropertyStore store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropertyValue value);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient
    {
        void Initialize(int shareMode, uint flags, long bufferDuration, long periodicity,
            IntPtr format, IntPtr sessionGuid);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, IntPtr closestMatch);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient3
    {
        // COM interfaces use the complete IAudioClient / IAudioClient2 vtable.
        void Initialize(int shareMode, uint flags, long duration, long period, IntPtr format, IntPtr session);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, IntPtr closestMatch);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        void IsOffloadCapable(int category, out int capable);
        void SetClientProperties(IntPtr properties);
        void GetBufferSizeLimits(IntPtr format, int eventDriven, out long minimum, out long maximum);
        void GetSharedModeEnginePeriod(IntPtr format, out uint normal, out uint fundamental,
            out uint minimum, out uint maximum);
        void GetCurrentSharedModeEnginePeriod(out IntPtr format, out uint period);
        void InitializeSharedAudioStream(uint flags, uint period, IntPtr format, IntPtr session);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IRenderClient
    {
        void GetBuffer(uint frames, out IntPtr data);
        void ReleaseBuffer(uint frames, uint flags);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICaptureClient
    {
        void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong position, out ulong qpc);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }
}
