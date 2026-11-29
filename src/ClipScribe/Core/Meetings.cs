using System.Diagnostics;
using System.Globalization;
using System.Text;
using ClipScribe.Windows;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ClipScribe.Core;

internal enum MeetingState { Recording, Ready, Recovered }

internal sealed class Meeting
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset Started { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? Ended { get; set; }
    public string Title { get; set; } = "";
    public string App { get; set; } = "";
    public uint SourceProcess { get; set; }
    public string Notes { get; set; } = "";
    public string Summary { get; set; } = "";
    public Guid? SummaryRun { get; set; }
    public double? SummaryCoveredThrough { get; set; }
    public List<string> Decisions { get; set; } = [];
    public List<MeetingTask> Tasks { get; set; } = [];
    public List<MeetingTopic> Topics { get; set; } = [];
    public bool AutoTitle { get; set; }
    public string[] Attendees { get; set; } = [];
    public string Gist { get; set; } = "";
    public List<MeetingQuestion> Questions { get; set; } = [];
    public MeetingState State { get; set; } = MeetingState.Recording;
    public List<MeetingRun> Runs { get; set; } = [];
    public List<Bookmark> Bookmarks { get; set; } = [];
    public Dictionary<Guid, Dictionary<string, string>> RunSpeakers { get; set; } = [];
    public Dictionary<string, string> SpeakersFor(MeetingRun run) =>
        RunSpeakers.GetValueOrDefault(run.Id) ?? (RunSpeakers[run.Id] = []);
    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? $"Meeting {Started.ToLocalTime():g}" : Title;
    public string ListLabel => $"{DisplayTitle}\n{Started.ToLocalTime():g}  ·  {State}" + (Gist.Length == 0 ? "" : $"\n{Gist}");
}

internal sealed record Bookmark(double Seconds, string Title);
internal sealed record MeetingQuestion(Guid RunId, string Question, string Answer, DateTimeOffset Created, double? CoveredThrough = null);
internal sealed record MeetingOptions(int Minutes = 5, bool SeparateTracks = false);
internal sealed record MeetingChunk(double Start, double Duration, string Track = "conversation", double LeadIn = 0);
internal sealed record CompletedPart(int Index, Transcription Transcript);

internal sealed class MeetingRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public ModelRoute Route { get; set; } = new(Service.OpenAI, "");
    public DateTimeOffset Created { get; set; } = DateTimeOffset.Now;
    public List<CompletedPart> Parts { get; set; } = [];
    public MeetingChunk[] Plan { get; set; } = [];
    public MeetingOptions Options { get; set; } = new();
    public string? SourceSignature { get; set; }
    public bool RemoveFillers { get; set; } = true;
    public string[] Vocabulary { get; set; } = [];
    public string? Error { get; set; }
    public bool Complete => Plan.Length > 0 && Parts.Count == Plan.Length;
    public string Label => $"{Route} · {Created.ToLocalTime():g} · {Parts.Count}/{Plan.Length}";
    public string Text => string.Join("\n\n", Parts.OrderBy(p => p.Index).Select(p => p.Transcript.Text));
    public IEnumerable<Segment> Segments => Parts.OrderBy(part => part.Index)
        .SelectMany(SegmentsFor).OrderBy(segment => segment.Start);

    public IEnumerable<Segment> SegmentsFor(CompletedPart part)
    {
        var block = Plan[part.Index];
        var offset = block.Start - block.LeadIn;
        var previous = Parts.FirstOrDefault(item => item.Index == part.Index - 1);
        foreach (var segment in part.Transcript.Segments)
        {
            var start = segment.Start + offset;
            var end = segment.End + offset;
            if (block.LeadIn > 0 && end <= block.Start && previous is not null &&
                previous.Transcript.Segments.Any(old =>
                    Math.Abs(old.Start + Plan[previous.Index].Start - Plan[previous.Index].LeadIn - start) < .5 &&
                    string.Equals(old.Text.Trim(), segment.Text.Trim(), StringComparison.OrdinalIgnoreCase)))
                continue;
            yield return segment with
            {
                Start = start, End = end,
                Speaker = segment.Speaker is null || Plan.Length == 1 ? segment.Speaker : $"{part.Index + 1}.{segment.Speaker}"
            };
        }
    }
}

internal sealed partial class Meetings(LocalFiles files, ProviderClient providers)
{
    public string Folder(Meeting meeting) => Path.Combine(files.Meetings, meeting.Id.ToString());
    private string Manifest(Meeting meeting) => Path.Combine(Folder(meeting), "meeting.json");
    public string Mic(Meeting meeting) => Path.Combine(Folder(meeting), "microphone.wav");
    public string SystemAudio(Meeting meeting) => Path.Combine(Folder(meeting), "system.wav");
    public string Imported(Meeting meeting) => Path.Combine(Folder(meeting), "original.wav");
    public string Mix(Meeting meeting) => Path.Combine(Folder(meeting), "conversation.wav");

    public void Save(Meeting meeting) => LocalFiles.Write(Manifest(meeting), meeting);

    public List<Meeting> Load()
    {
        var result = new List<Meeting>();
        foreach (var folder in Directory.EnumerateDirectories(files.Meetings))
        {
            Meeting? meeting;
            try { meeting = LocalFiles.Read<Meeting>(Path.Combine(folder, "meeting.json")); }
            catch (System.Text.Json.JsonException) { continue; }
            if (meeting is null || Path.GetFileName(folder) != meeting.Id.ToString()) continue;
            if (meeting.State == MeetingState.Recording)
            {
                meeting.State = MeetingState.Recovered;
                Save(meeting);
            }
            result.Add(meeting);
        }
        return result.OrderByDescending(meeting => meeting.Started).ToList();
    }

    public Meeting Create(string app = "", uint process = 0)
    {
        var meeting = new Meeting { App = app, SourceProcess = process };
        Directory.CreateDirectory(Folder(meeting));
        Save(meeting);
        return meeting;
    }

    public async Task<Meeting> ImportAsync(string path, CancellationToken ct)
    {
        var meeting = Create();
        meeting.Title = Path.GetFileNameWithoutExtension(path);
        try
        {
            await Task.Run(() =>
            {
                var target = Imported(meeting);
                using var input = new MediaFoundationReader(path);
                using var writer = new WaveFileWriter(target + ".tmp", input.WaveFormat);
                var buffer = new byte[65536 - 65536 % input.WaveFormat.BlockAlign];
                for (var size = input.Read(buffer, 0, buffer.Length); size > 0; size = input.Read(buffer, 0, buffer.Length))
                {
                    ct.ThrowIfCancellationRequested();
                    writer.Write(buffer, 0, size);
                }
                writer.Flush();
            }, ct);
            File.Move(Imported(meeting) + ".tmp", Imported(meeting));
            meeting.Ended = DateTimeOffset.Now;
            meeting.State = MeetingState.Ready;
            Save(meeting);
            return meeting;
        }
        catch
        {
            File.Delete(Imported(meeting) + ".tmp");
            meeting.State = MeetingState.Recovered;
            Save(meeting);
            throw;
        }
    }

    public Task<string> EnsureMixAsync(Meeting meeting, CancellationToken ct) => PrepareAsync(meeting, "conversation", ct);

    private Task<string> PrepareAsync(Meeting meeting, string track, CancellationToken ct) => Task.Run(() =>
    {
        var inputs = track switch
        {
            "microphone" => new[] { Mic(meeting) },
            "system" => new[] { SystemAudio(meeting) },
            "imported" => new[] { Imported(meeting) },
            _ => new[] { Imported(meeting), Mic(meeting), SystemAudio(meeting) }
        };
        inputs = inputs.Where(File.Exists).ToArray();
        var output = track == "conversation" ? Mix(meeting) : Path.Combine(Folder(meeting), track + "-normalized.wav");
        if (inputs.Length > 0 && File.Exists(output) && inputs.All(path => File.GetLastWriteTimeUtc(path) <= File.GetLastWriteTimeUtc(output))) return output;
        var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var sources = new List<WaveFileReader>();
        try
        {
            foreach (var path in inputs)
            {
                try
                {
                    var source = new WaveFileReader(path);
                    if (source.Length != 0) sources.Add(source);
                    else source.Dispose();
                }
                catch (FormatException) when (meeting.State == MeetingState.Recovered) { }
            }
            if (sources.Count == 0) throw new InvalidOperationException("This meeting has no recoverable audio.");

            var tracks = sources.Select(source =>
            {
                ISampleProvider samples = source.ToSampleProvider();
                if (samples.WaveFormat.Channels != 1) samples = new MonoSamples(samples);
                return (ISampleProvider)new WdlResamplingSampleProvider(samples, 16000);
            }).ToArray();
            var mix = new MixingSampleProvider(tracks);
            var buffer = new float[16000];
            using (var writer = new WaveFileWriter(temporary, new WaveFormat(16000, 16, 1)))
            {
                for (var count = mix.Read(buffer.AsSpan()); count > 0; count = mix.Read(buffer.AsSpan()))
                {
                    ct.ThrowIfCancellationRequested();
                    if (tracks.Length > 1)
                        for (var sample = 0; sample < count; sample++) buffer[sample] *= .65f;
                    writer.WriteSamples(buffer, 0, count);
                }
            }
            File.Move(temporary, output, true);
            return output;
        }
        finally
        {
            foreach (var source in sources) source.Dispose();
            File.Delete(temporary);
        }
    }, ct);

    public async Task<MeetingRun> TranscribeAsync(Meeting meeting, MeetingRun? resume, ModelRoute route, bool removeFillers,
        Action progress, CancellationToken ct, MeetingOptions? options = null, string[]? vocabulary = null)
    {
        var signature = string.Join("|", new[] { Mic(meeting), SystemAudio(meeting), Imported(meeting) }.Where(File.Exists)
            .Select(path => { var info = new FileInfo(path); return $"{info.Name}:{info.Length}:{info.LastWriteTimeUtc.Ticks}"; }));
        if (resume?.SourceSignature is { } original && original != signature)
            throw new InvalidOperationException("The source audio changed. Start a new transcription.");
        if (resume?.Complete == true) return resume;
        var run = new MeetingRun
        {
            Route = (resume?.Route ?? route).Resolve(Job.Meeting),
            SourceSignature = signature, RemoveFillers = resume?.RemoveFillers ?? removeFillers,
            Options = resume?.Options ?? options ?? new(), Vocabulary = resume?.Vocabulary ?? vocabulary ?? [],
            Parts = resume is null ? [] : [.. resume.Parts]
        };
        var tracks = resume is not null ? resume.Plan.Select(block => block.Track).Distinct().ToArray() :
            !run.Options.SeparateTracks ? ["conversation"] :
            new[] { ("microphone", Mic(meeting)), ("system", SystemAudio(meeting)), ("imported", Imported(meeting)) }
                .Where(pair => File.Exists(pair.Item2)).Select(pair => pair.Item1).ToArray();
        var audio = new Dictionary<string, string>();
        foreach (var track in tracks) audio.Add(track, await PrepareAsync(meeting, track, ct));
        run.Plan = resume?.Plan ?? await Task.Run(() => audio.SelectMany(pair =>
        {
            using var wave = new WaveFileReader(pair.Value);
            return MakePlan(wave, run.Route, run.Options, pair.Key, ct).ToArray();
        }).ToArray(), ct);
        if (run.Plan.Length == 0) throw new InvalidOperationException("This meeting has no complete audio samples.");
        if (resume is not null && meeting.RunSpeakers.TryGetValue(resume.Id, out var names))
            meeting.RunSpeakers[run.Id] = new Dictionary<string, string>(names);
        meeting.Runs.Add(run);
        run.Error = null;
        Save(meeting);
        try
        {
            for (var index = 0; index < run.Plan.Length; index++)
            {
                if (run.Parts.Any(part => part.Index == index)) continue;
                ct.ThrowIfCancellationRequested();
                var chunk = run.Plan[index];
                var work = Path.Combine(Folder(meeting), $"part-{run.Id:N}-{index}.wav");
                try
                {
                    await Task.Run(() =>
                    {
                        using var source = new WaveFileReader(audio[chunk.Track]);
                        MakeChunk(source, work, chunk, ct);
                    }, ct);
                    var transcript = await RequestPartAsync(run, work, ct);
                    if (transcript.Segments.Any(segment => !double.IsFinite(segment.Start) || !double.IsFinite(segment.End) ||
                        segment.Start < 0 || segment.End < segment.Start || segment.End > chunk.Duration + chunk.LeadIn + 2))
                        throw new ProviderException($"Provider timestamps fell outside audio block {index + 1}.");
                    run.Parts.Add(new CompletedPart(index, transcript));
                    Save(meeting);
                    progress();
                }
                finally { File.Delete(work); }
            }
        }
        catch (Exception error)
        {
            run.Error = error is OperationCanceledException ? "Paused. Resume to continue from the last completed part." : error.Message;
            Save(meeting);
            throw;
        }
        return run;
    }

    private async Task<Transcription> RequestPartAsync(MeetingRun run, string path, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await providers.TranscribeAsync(run.Route, path, null, run.Vocabulary, run.RemoveFillers, ct, meeting: true); }
            catch (ProviderException error) when (error.Retryable && attempt < 2)
            { await Task.Delay(TimeSpan.FromSeconds(2 << attempt), ct); }
        }
    }

    private static IEnumerable<MeetingChunk> MakePlan(WaveFileReader wave, ModelRoute route, MeetingOptions options,
        string track, CancellationToken ct)
    {
        var nativeTiming = route.Service is Service.Mistral or Service.XAI ||
            route.Service == Service.OpenAI && (route.Model == "whisper-1" || route.Model.Contains("diarize"));
        var longWindow = route.Service is Service.Mistral or Service.XAI || route.Service == Service.OpenAI && route.Model == "whisper-1";
        var maximum = longWindow ? Math.Clamp(options.Minutes, 2, 10) * 60 : 120;
        var total = wave.TotalTime.TotalSeconds;
        var leadIn = 0.0;
        for (var start = 0.0; start < total;)
        {
            ct.ThrowIfCancellationRequested();
            var hardEnd = Math.Min(total, start + maximum - leadIn);
            var pause = hardEnd == total ? hardEnd : FindPause(wave, hardEnd - 12, hardEnd);
            var end = pause ?? hardEnd;
            yield return new MeetingChunk(start, end - start, track, leadIn);
            leadIn = pause is null && nativeTiming ? 2 : 0;
            start = end;
        }
    }

    private static double? FindPause(WaveFileReader wave, double from, double to)
    {
        var frame = wave.WaveFormat.SampleRate;
        wave.Position = (long)(from * frame) * wave.BlockAlign;
        var samples = frame / 10;
        var buffer = new byte[samples * 2];
        var quiet = 0;
        double? pause = null;
        for (var start = from; start < to && wave.Read(buffer, 0, buffer.Length) == buffer.Length; start += .1)
        {
            var energy = 0.0;
            for (var index = 0; index < buffer.Length; index += 2)
            {
                var sample = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(index, 2)) / 32768.0;
                energy += sample * sample;
            }
            quiet = energy / samples < .00015 ? quiet + 1 : 0;
            if (quiet >= 4) pause = start - .15;
        }
        return pause;
    }

    private static void MakeChunk(WaveFileReader source, string path, MeetingChunk chunk, CancellationToken ct)
    {
        var format = source.WaveFormat;
        var start = (long)((chunk.Start - chunk.LeadIn) * format.SampleRate) * format.BlockAlign;
        var remaining = (long)Math.Ceiling((chunk.Duration + chunk.LeadIn) * format.SampleRate) * format.BlockAlign;
        source.Position = start;
        using var writer = new WaveFileWriter(path, format);
        var buffer = new byte[32000];
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            var count = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (count == 0) break;
            writer.Write(buffer, 0, count);
            remaining -= count;
        }
    }

    public static string Markdown(Meeting meeting, MeetingRun? run)
    {
        var markdown = new StringBuilder().AppendLine("# " + meeting.DisplayTitle).AppendLine()
            .AppendLine(meeting.Started.ToLocalTime().ToString("f", CultureInfo.CurrentCulture));
        if (meeting.Ended is { } end && end >= meeting.Started)
            markdown.AppendLine($"Duration: {Time((end - meeting.Started).TotalSeconds)}");
        if (!string.IsNullOrWhiteSpace(meeting.Summary) || meeting.SummaryCoveredThrough is not null)
        {
            markdown.AppendLine().AppendLine("## Summary").AppendLine();
            if (meeting.SummaryCoveredThrough is { } covered)
                markdown.AppendLine("> " + MeetingContext.CoverageNotice(covered)).AppendLine();
            if (!string.IsNullOrWhiteSpace(meeting.Summary)) markdown.AppendLine(meeting.Summary);
        }
        if (meeting.Decisions.Count > 0) markdown.AppendLine().AppendLine("### Decisions").AppendJoin('\n', meeting.Decisions.Select(decision => "- " + decision)).AppendLine();
        if (meeting.Tasks.Count > 0) markdown.AppendLine().AppendLine("### Action items").AppendJoin('\n', meeting.Tasks.Select(task =>
            $"- [{(task.Done ? 'x' : ' ')}] {task.Text}" + (task.Owner is null ? "" : $" · {task.Owner}"))).AppendLine();
        if (!string.IsNullOrWhiteSpace(meeting.Notes)) markdown.AppendLine().AppendLine("## My notes").AppendLine().AppendLine(meeting.Notes);
        if (meeting.Bookmarks.Count > 0)
        {
            markdown.AppendLine().AppendLine("## Bookmarks").AppendLine();
            foreach (var bookmark in meeting.Bookmarks.OrderBy(bookmark => bookmark.Seconds))
                markdown.AppendLine($"- {Time(bookmark.Seconds)} — {bookmark.Title}");
        }
        if (run is null) return markdown.ToString();
        markdown.AppendLine().AppendLine(run.Complete ? "## Transcript" : "## Partial transcript").AppendLine().AppendLine(run.Route.ToString()).AppendLine();
        if (run.Route.Service == Service.Google) markdown.AppendLine("Timestamps and speakers in this version are model estimates.").AppendLine();
        foreach (var part in run.Parts.OrderBy(part => part.Index))
        {
            var block = run.Plan[part.Index];
            var track = block.Track == "conversation" ? "" : $"{block.Track} · ";
            if (part.Transcript.Segments.Length == 0)
            {
                markdown.AppendLine($"[{Time(block.Start)}–{Time(block.Start + block.Duration)}] {track}{part.Transcript.Text}").AppendLine();
                continue;
            }
            foreach (var segment in run.SegmentsFor(part))
            {
                var id = segment.Speaker;
                var speaker = id is null ? "" : meeting.SpeakersFor(run).GetValueOrDefault(id, $"Speaker {id}") + " · ";
                markdown.AppendLine($"[{Time(segment.Start)}] {track}{speaker}{segment.Text}").AppendLine();
            }
        }
        return markdown.ToString();
    }

    public static string Time(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"hh\:mm\:ss");

    internal sealed class MonoSamples(ISampleProvider source) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        private float[] buffer = [];

        public int Read(float[] output, int offset, int count) => Read(output.AsSpan(offset, count));

        public int Read(Span<float> output)
        {
            var count = output.Length;
            var channels = source.WaveFormat.Channels;
            if (buffer.Length < count * channels) buffer = new float[count * channels];
            var frames = source.Read(buffer.AsSpan(0, count * channels)) / channels;
            for (var index = 0; index < frames; index++)
            {
                var sum = 0f;
                for (var channel = 0; channel < channels; channel++) sum += buffer[index * channels + channel];
                output[index] = sum / channels;
            }
            return frames;
        }
    }
}

internal sealed class MeetingCapture : IAsyncDisposable
{
    private readonly AudioCapture microphone;
    private readonly AudioCapture? loopback;
    public Meeting Meeting { get; }
    public long Clock { get; }
    public float Peak => microphone.Peak;
    public Task<Exception?> MicrophoneStopped => microphone.Stopped;
    public Task<Exception?>? SystemStopped => loopback?.Stopped;

    private MeetingCapture(Meeting meeting, long clock, AudioCapture microphone, AudioCapture? loopback)
    {
        Meeting = meeting;
        Clock = clock;
        this.microphone = microphone;
        this.loopback = loopback;
    }

    public static async Task<MeetingCapture> StartAsync(Meetings store, Meeting meeting, string device, bool microphoneOnly, bool scoped)
    {
        var clock = Stopwatch.GetTimestamp();
        var mic = await AudioCapture.StartAsync(store.Mic(meeting), device, meeting: true, clock: clock);
        try
        {
            var system = microphoneOnly ? null : await AudioCapture.StartAsync(store.SystemAudio(meeting), meeting: true,
                loopback: true, process: scoped ? meeting.SourceProcess : 0, clock: clock);
            return new MeetingCapture(meeting, clock, mic, system);
        }
        catch
        {
            await mic.DisposeAsync();
            throw;
        }
    }

    public Task StopAsync()
    {
        var end = Stopwatch.GetTimestamp();
        return Task.WhenAll(microphone.StopAsync(end), loopback?.StopAsync(end) ?? Task.CompletedTask);
    }

    public async ValueTask DisposeAsync()
    {
        try { await microphone.DisposeAsync(); }
        finally { if (loopback is not null) await loopback.DisposeAsync(); }
    }
}
