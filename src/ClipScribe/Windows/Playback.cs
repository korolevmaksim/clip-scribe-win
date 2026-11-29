using ClipScribe.Core;
using NAudio.Wave;

namespace ClipScribe.Windows;

internal static class Playback
{
    public static Task FileAsync(string path, TimeSpan position, CancellationToken ct) => Task.Run(async () =>
    {
        using var reader = new MediaFoundationReader(path);
        if (position > TimeSpan.Zero && position < reader.TotalTime) reader.CurrentTime = position;
        await PlayAsync(reader, ct).ConfigureAwait(false);
    }, ct);

    public static Task MemoryAsync(SpeechAudio audio, CancellationToken ct) => Task.Run(async () =>
    {
        using var data = new MemoryStream(audio.Data, writable: false);
        using WaveStream reader = audio.Wav ? new WaveFileReader(data) :
            new StreamMediaFoundationReader(data, contentType: "audio/mpeg", originName: "speech.mp3");
        await PlayAsync(reader, ct).ConfigureAwait(false);
    }, ct);

    private static async Task PlayAsync(IWaveProvider source, CancellationToken ct)
    {
        await using var output = new WasapiPlayerBuilder().Build();
        var completed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped += (_, args) => completed.TrySetResult(args.Exception);
        output.Init(source);
        output.Play();
        try
        {
            if (await completed.Task.WaitAsync(ct).ConfigureAwait(false) is { } error)
                throw new IOException("Windows could not play the audio.", error);
        }
        finally { output.Stop(); }
    }
}
