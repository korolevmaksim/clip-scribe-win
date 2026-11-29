using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ClipScribe.Windows;

internal sealed record AudioDevice(string Id, string Name)
{
    public override string ToString() => Name;
}

internal sealed class AudioCapture : IAsyncDisposable
{
    private readonly WaveFileWriter writer;
    private readonly FileStream rawAudio;
    private readonly WasapiRecorder recorder;
    private readonly TaskCompletionSource<Exception?> stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object sync = new();
    private readonly long clockOrigin;
    private readonly long clock100ns;
    private readonly bool align;
    private readonly byte[] zeros = new byte[32 * 1024];
    private long frames;
    private long lastFlush;
    private long lastDurableFlush;
    private Exception? writeError;
    private bool finished;
    private float peak;
    public string Path { get; }
    public float Peak => Volatile.Read(ref peak);
    public Task<Exception?> Stopped => stopped.Task;

    public static IReadOnlyList<AudioDevice> Microphones()
    {
        using var devices = new MMDeviceEnumerator();
        var output = new List<AudioDevice> { new("", "Windows default") };
        foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (device) output.Add(new AudioDevice(device.ID, device.FriendlyName));
        }
        return output;
    }

    public static Task<AudioCapture> StartAsync(string path, string microphone = "", bool meeting = false,
        bool loopback = false, uint process = 0, long clock = 0) => Task.Run(async () =>
    {
        var builder = new WasapiRecorderBuilder().WithBufferLength(50);
        if (loopback)
        {
            if (process == 0) builder.WithLoopbackCapture();
            else builder.WithProcessLoopback(process, ProcessLoopbackMode.IncludeTargetProcessTree);
        }
        else
        {
            builder.WithFormat(new WaveFormat(meeting ? 48000 : 16000, 16, 1));
            if (microphone.Length == 0 && meeting) builder.WithDefaultDeviceStreamRouting();
        }

        using var devices = new MMDeviceEnumerator();
        using var chosen = !loopback && microphone.Length != 0 ? devices.GetDevice(microphone) : null;
        if (chosen is not null) builder.WithDevice(chosen);
        var capture = new AudioCapture(path, await builder.BuildAsync().ConfigureAwait(false), meeting, clock);
        try
        {
            capture.recorder.StartRecording();
            return capture;
        }
        catch
        {
            await capture.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    });

    private AudioCapture(string path, WasapiRecorder recorder, bool align, long clock)
    {
        this.recorder = recorder;
        this.align = align;
        Path = path;
        clockOrigin = clock == 0 ? Stopwatch.GetTimestamp() : clock;
        clock100ns = (long)((double)clockOrigin / Stopwatch.Frequency * TimeSpan.TicksPerSecond);
        lastFlush = lastDurableFlush = Stopwatch.GetTimestamp();
        try
        {
            rawAudio = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            try
            {
                writer = new WaveFileWriter(rawAudio, recorder.WaveFormat);
                writer.Flush();
            }
            catch { rawAudio.Dispose(); throw; }
        }
        catch { recorder.Dispose(); throw; }
        recorder.DataAvailable += (buffer, _, _, position) => OnBuffer(buffer, (long)position);
        recorder.RecordingStopped += (_, args) => stopped.TrySetResult(args.Exception ?? writeError);
    }

    private void OnBuffer(ReadOnlySpan<byte> buffer, long qpcPosition)
    {
        lock (sync)
        {
            if (finished || writeError is not null) return;
            try
            {
                var format = writer.WaveFormat;
                if (align && qpcPosition > 0)
                {
                    var ticks = Math.Max(0, qpcPosition - clock100ns);
                    var position = (long)(ticks * (double)format.SampleRate / TimeSpan.TicksPerSecond);
                    var latestPlausible = (long)((Stopwatch.GetElapsedTime(clockOrigin).TotalSeconds + .5) * format.SampleRate);
                    if (position <= latestPlausible && position - frames > format.SampleRate / 100)
                        PadTo(position);
                }

                var size = buffer.Length - buffer.Length % format.BlockAlign;
                writer.Write(buffer[..size]);
                frames += size / format.BlockAlign;

                if (format.BitsPerSample == 16)
                {
                    var highest = 0;
                    for (var offset = 0; offset + 1 < size; offset += 16)
                    {
                        var value = (short)(buffer[offset] | buffer[offset + 1] << 8);
                        highest = Math.Max(highest, Math.Abs((int)value));
                    }
                    Volatile.Write(ref peak, highest / 32768f);
                }

                if (Stopwatch.GetElapsedTime(lastFlush).TotalSeconds >= 1)
                {
                    writer.Flush();
                    lastFlush = Stopwatch.GetTimestamp();
                    if (Stopwatch.GetElapsedTime(lastDurableFlush).TotalSeconds >= 5)
                    {
                        rawAudio.Flush(flushToDisk: true);
                        lastDurableFlush = lastFlush;
                    }
                }
            }
            catch (Exception error)
            {
                writeError = error;
                stopped.TrySetResult(error);
            }
        }
    }

    private void PadTo(long position)
    {
        var alignSize = writer.WaveFormat.BlockAlign;
        while (frames < position)
        {
            var samples = (int)Math.Min(position - frames, zeros.Length / alignSize);
            writer.Write(zeros, 0, samples * alignSize);
            frames += samples;
        }
    }

    public async Task StopAsync(long end = 0)
    {
        recorder.StopRecording();
        var failure = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        FinishWaveFile(failure is null ? end : 0, flushToDisk: true);
        if (failure is not null) throw new IOException("Audio capture was interrupted. Check the audio device.", failure);
    }

    private void FinishWaveFile(long end, bool flushToDisk)
    {
        lock (sync)
        {
            if (finished) return;
            finished = true;
            try
            {
                try
                {
                    if (align && end > clockOrigin)
                        PadTo((long)(Stopwatch.GetElapsedTime(clockOrigin, end).TotalSeconds * writer.WaveFormat.SampleRate));
                }
                finally { writer.Dispose(); }
                if (flushToDisk) rawAudio.Flush(flushToDisk: true);
            }
            finally { rawAudio.Dispose(); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await recorder.DisposeAsync().ConfigureAwait(false); }
        finally { FinishWaveFile(0, flushToDisk: false); }
    }
}
