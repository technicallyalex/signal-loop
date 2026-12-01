using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

internal sealed class AcousticMeasurement
{
    private const int Rate = AudioDevices.SampleRate;
    private const int WindowMilliseconds = 1100;
    internal const int SampleIntervalMilliseconds = 1200;
    // Allow capture delivery to catch up before correlating the full 1.1 second search window.
    private const int CaptureMilliseconds = WindowMilliseconds + 50;
    private const int ScanStride = 3;
    private const int PulseFrames = 576;
    private const uint Silent = 2;
    private readonly short[] pulse = new short[PulseFrames];
    private readonly short[] recorded = new short[Rate * WindowMilliseconds / 1000 + PulseFrames];
    private readonly bool[] available = new bool[Rate * WindowMilliseconds / 1000 + PulseFrames];
    private readonly double pulseEnergy;
    private short[] packet = new short[2048];
    private long capturePosition;
    private long captureOffset;
    private bool hasCaptureAnchor;

    internal AcousticMeasurement()
    {
        for (int i = 0; i < pulse.Length; i++)
        {
            double t = i / (double)Rate;
            double envelope = Math.Pow(Math.Sin(Math.PI * i / (pulse.Length - 1)), 2);
            double phase = 2 * Math.PI * (700 * t + 0.5 * (3000 - 700) * Rate / pulse.Length * t * t);
            pulse[i] = (short)(1500 * envelope * Math.Sin(phase));
            if (i % ScanStride == 0)
                pulseEnergy += (double)pulse[i] * pulse[i];
        }
    }

    internal void Run(string outputId, string inputId, AudioDevices.PlaybackMode mode,
        CancellationToken cancel, Action<AudioDevices.PathMetrics> streamOpened, Action<double?> update)
    {
        using (var measurement = new Mutex(false, @"Local\SignalLoop.Measurement"))
        {
            bool acquired;
            try { acquired = measurement.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                throw new InvalidOperationException("A test is already running. Stop it in Signal Loop or on Stream Deck, then try again.");
            try
            {
                cancel.ThrowIfCancellationRequested();
                Measure(outputId, inputId, mode, cancel, streamOpened, update);
            }
            finally { measurement.ReleaseMutex(); }
        }
    }

    private void Measure(string outputId, string inputId, AudioDevices.PlaybackMode mode,
        CancellationToken cancel, Action<AudioDevices.PathMetrics> streamOpened, Action<double?> update)
    {
        AudioDevices.IAudioClient input = null, output = null;
        AudioDevices.ICaptureClient capture = null;
        AudioDevices.IRenderClient render = null;
        var ready = new AutoResetEvent(false);
        IntPtr mmcss = IntPtr.Zero;
        try
        {
            AudioDevices.RenderFormat format, captureFormat;
            input = AudioDevices.Open(inputId, true, AudioDevices.PlaybackMode.Standard, out captureFormat);
            capture = AudioDevices.Service<AudioDevices.ICaptureClient>(input);
            cancel.ThrowIfCancellationRequested();
            output = AudioDevices.Open(outputId, false, mode, out format);
            cancel.ThrowIfCancellationRequested();
            render = AudioDevices.Service<AudioDevices.IRenderClient>(output);
            bool standard = mode == AudioDevices.PlaybackMode.Standard;
            if (!standard)
            {
                int taskIndex = 0;
                mmcss = AvSetMmThreadCharacteristics("Pro Audio", ref taskIndex);
                output.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
            }
            uint capacity, captureCapacity;
            output.GetBufferSize(out capacity);
            input.GetBufferSize(out captureCapacity);
            byte[] chirp = EncodeChirp(format);
            int chirpOffset = chirp.Length;
            var renderPacket = new byte[checked((int)capacity * format.Block)];
            bool exclusive = mode == AudioDevices.PlaybackMode.Exclusive;
            uint target = format.PeriodFrames > 0
                ? Math.Min(capacity, (uint)(format.PeriodFrames + format.Rate / 1000))
                : capacity;
            uint standardStartFrames = Math.Min(capacity, (uint)pulse.Length);

            cancel.ThrowIfCancellationRequested();
            FillSilence(render, target);
            input.Start();
            cancel.ThrowIfCancellationRequested();
            output.Start();
            streamOpened(new AudioDevices.PathMetrics {
                playback = AudioDevices.Describe(output, format, capacity, exclusive),
                capture = AudioDevices.Describe(input, captureFormat, captureCapacity, false)
            });
            var clock = Stopwatch.StartNew();
            long nextPulse = 400;
            long captureUntil = 0;
            long submittedAt = 0;
            long lastEvent = 0;
            Task<double?> detection = null;
            var handles = new[] { cancel.WaitHandle, ready };
            while (true)
            {
                int signal = standard
                    ? (cancel.WaitHandle.WaitOne(3) ? 0 : 1)
                    : WaitHandle.WaitAny(handles, 25);
                if (signal == 0) break;
                ReadCapture(capture, submittedAt, cancel);
                if (cancel.IsCancellationRequested) break;
                long now = clock.ElapsedMilliseconds;
                if (detection != null && detection.IsCompleted)
                {
                    update(detection.GetAwaiter().GetResult());
                    detection = null;
                }
                if (submittedAt != 0 && now >= captureUntil)
                {
                    if (detection == null)
                    {
                        var samples = (short[])recorded.Clone();
                        var valid = (bool[])available.Clone();
                        detection = Task.Run(() => Detect(samples, valid));
                    }
                    submittedAt = 0;
                }

                if (signal == WaitHandle.WaitTimeout)
                {
                    if (now - lastEvent > 1000)
                        throw new InvalidOperationException("The playback output stopped responding. Reconnect it or try Standard (shared).");
                    continue;
                }
                lastEvent = now;
                uint padding = 0;
                if (!exclusive) output.GetCurrentPadding(out padding);
                uint writable = padding < target ? target - padding : 0;
                if (writable == 0) continue;

                bool begin = submittedAt == 0 && now >= nextPulse;
                if (begin && standard && writable < standardStartFrames) continue;
                if (begin)
                {
                    Array.Clear(available, 0, available.Length);
                    hasCaptureAnchor = false;
                    chirpOffset = 0;
                }
                if (chirpOffset == chirp.Length)
                {
                    FillSilence(render, writable);
                    continue;
                }

                int bytes = checked((int)writable * format.Block);
                int count = Math.Min(bytes, chirp.Length - chirpOffset);
                Buffer.BlockCopy(chirp, chirpOffset, renderPacket, 0, count);
                Array.Clear(renderPacket, count, bytes - count);
                IntPtr destination;
                render.GetBuffer(writable, out destination);
                uint flags = Silent;
                try
                {
                    Marshal.Copy(renderPacket, 0, destination, bytes);
                    if (begin)
                    {
                        submittedAt = Timestamp();
                        long sent = clock.ElapsedMilliseconds;
                        captureUntil = sent + CaptureMilliseconds;
                        nextPulse = sent + SampleIntervalMilliseconds;
                    }
                    flags = 0;
                }
                finally { render.ReleaseBuffer(writable, flags); }
                chirpOffset += count;
            }
        }
        finally
        {
            try { CloseStream(output, render); }
            finally
            {
                try { CloseStream(input, capture); }
                finally
                {
                    ready.Dispose();
                    if (mmcss != IntPtr.Zero) AvRevertMmThreadCharacteristics(mmcss);
                }
            }
        }
    }

    [DllImport("avrt.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr AvSetMmThreadCharacteristics(string taskName, ref int taskIndex);

    [DllImport("avrt.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

    private byte[] EncodeChirp(AudioDevices.RenderFormat format)
    {
        int frames = (int)Math.Round(pulse.Length * (double)format.Rate / Rate);
        byte[] encoded = new byte[frames * format.Block];
        int sampleBytes = format.Bits / 8;
        for (int frame = 0; frame < frames; frame++)
        {
            double index = frame * (double)Rate / format.Rate;
            int first = Math.Min((int)index, pulse.Length - 1);
            int second = Math.Min(first + 1, pulse.Length - 1);
            int sample = (int)Math.Round(pulse[first] + (pulse[second] - pulse[first]) * (index - first));
            int bits = format.Float
                ? BitConverter.ToInt32(BitConverter.GetBytes(sample / 32768f), 0)
                : sample << (format.Bits - 16);
            for (int channel = 0; channel < Math.Min(format.Channels, 2); channel++)
            {
                int destination = frame * format.Block + channel * sampleBytes;
                for (int b = 0; b < sampleBytes; b++)
                    encoded[destination + b] = (byte)(bits >> (8 * b));
            }
        }
        return encoded;
    }

    private static void CloseStream(AudioDevices.IAudioClient client, object service)
    {
        if (client == null) return;
        try
        {
            client.Stop();
            client.Reset();
        }
        catch (COMException error)
        {
            // A disconnected driver can reject stream commands. Release both references anyway.
            Trace.TraceWarning("Signal Loop could not stop or reset the audio stream: {0:X8}", error.HResult);
        }
        finally
        {
            // WASAPI keeps the stream alive while a GetService reference remains.
            try { AudioDevices.Release(service); }
            finally { AudioDevices.Release(client); }
        }
    }

    private static long Timestamp()
    {
        return (long)(Stopwatch.GetTimestamp() * (10000000.0 / Stopwatch.Frequency));
    }

    private static void FillSilence(AudioDevices.IRenderClient render, uint frames)
    {
        if (frames == 0) return;
        IntPtr ignored;
        render.GetBuffer(frames, out ignored);
        render.ReleaseBuffer(frames, Silent);
    }

    private void ReadCapture(AudioDevices.ICaptureClient capture, long submittedAt, CancellationToken cancel)
    {
        uint pending;
        capture.GetNextPacketSize(out pending);
        while (pending > 0 && !cancel.IsCancellationRequested)
        {
            IntPtr data;
            uint frames, flags;
            ulong position, qpc;
            capture.GetBuffer(out data, out frames, out flags, out position, out qpc);
            try
            {
                const uint timestampError = 4;
                int start;
                if (submittedAt != 0 && qpc != 0 && (flags & timestampError) == 0 &&
                    CaptureStart(position, qpc, submittedAt, out start))
                {
                    int first = Math.Max(0, -start);
                    int end = Math.Min((int)frames, recorded.Length - start);
                    if (first < end)
                    {
                        bool silent = (flags & Silent) != 0;
                        if (!silent)
                        {
                            if (packet.Length < frames) packet = new short[frames];
                            Marshal.Copy(data, packet, 0, (int)frames);
                        }
                        for (int i = first; i < end; i++)
                        {
                            recorded[start + i] = silent ? (short)0 : packet[i];
                            available[start + i] = true;
                        }
                    }
                }
            }
            finally { capture.ReleaseBuffer(frames); }
            capture.GetNextPacketSize(out pending);
        }
    }

    private bool CaptureStart(ulong position, ulong qpc, long submittedAt, out int packetStart)
    {
        const long maxFrameOffset = Rate * 2;
        long timestampOffset = (long)Math.Round(((long)qpc - submittedAt) * (Rate / 10000000.0));
        packetStart = 0;
        if (timestampOffset <= -maxFrameOffset || timestampOffset >= recorded.Length) return false;
        if (!hasCaptureAnchor)
        {
            hasCaptureAnchor = true;
            capturePosition = (long)position;
            captureOffset = timestampOffset;
        }
        // Use the packet timestamps to align the two streams. Within a chirp,
        // use capture-frame positions to avoid stretching gaps from timestamp jitter.
        long offset = captureOffset + (long)position - capturePosition;
        if (offset <= -maxFrameOffset || offset >= recorded.Length ||
            Math.Abs(offset - timestampOffset) > Rate / 100) return false;
        packetStart = (int)offset;
        return true;
    }

    private double? Detect(short[] samples, bool[] valid)
    {
        const double minScore = 0.50;
        int best = -1;
        double bestScore = minScore;
        int last = samples.Length - pulse.Length;
        for (int i = 0; i <= last; i += ScanStride)
        {
            double score = Score(samples, valid, i);
            if (score <= bestScore) continue;
            best = i;
            bestScore = score;
        }
        if (best < 0) return null;

        int refined = best;
        for (int i = Math.Max(0, best - ScanStride + 1); i <= Math.Min(last, best + ScanStride - 1); i++)
        {
            double score = Score(samples, valid, i);
            if (score <= bestScore) continue;
            refined = i;
            bestScore = score;
        }
        return refined * 1000.0 / Rate;
    }

    private double Score(short[] samples, bool[] valid, int start)
    {
        double dot = 0, energy = 0;
        for (int i = 0; i < pulse.Length; i += ScanStride)
        {
            if (!valid[start + i]) return 0;
            double sample = samples[start + i];
            dot += sample * pulse[i];
            energy += sample * sample;
        }

        // Reject silence and very low-level noise before normalizing correlation.
        return energy < 12000 ? 0 : Math.Abs(dot) / Math.Sqrt(pulseEnergy * energy);
    }
}
