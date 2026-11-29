using System.IO.Compression;
using System.Text.Json;
using NAudio.Wave;

namespace ClipScribe.Core;

internal sealed partial class Meetings
{
    public bool HasAudio(Meeting meeting) => new[] { Mic(meeting), SystemAudio(meeting), Imported(meeting) }
        .Any(path => File.Exists(path) && new FileInfo(path).Length > 80);

    public async Task ExportOriginalAsync(Meeting meeting, string destination, CancellationToken ct)
    {
        var tracks = new[] { Mic(meeting), SystemAudio(meeting), Imported(meeting) }.Where(File.Exists).ToArray();
        if (tracks.Length == 0) throw new InvalidOperationException("This meeting has no saved audio.");
        await PublishFileAsync(meeting, destination, async temporary =>
        {
            await using var output = File.Create(temporary);
            using var zip = new ZipArchive(output, ZipArchiveMode.Create, true);
            var manifest = new List<object>();
            foreach (var path in tracks)
            {
                var name = Path.GetFileName(path);
                double? duration;
                try { using var reader = new WaveFileReader(path); duration = reader.TotalTime.TotalSeconds; }
                catch (FormatException) { duration = null; }
                var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
                await using var target = entry.Open();
                await using var source = File.OpenRead(path);
                await source.CopyToAsync(target, ct).ConfigureAwait(false);
                manifest.Add(new { file = name, offset = 0, seconds = duration, bytes = source.Length });
            }
            await using var metadata = zip.CreateEntry("manifest.json").Open();
            await JsonSerializer.SerializeAsync(metadata, new { schema = 1, meeting.Id, meeting.Started, meeting.Ended, tracks = manifest },
                LocalFiles.Json, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public Task ExportTrackAsync(Meeting meeting, string source, string destination, CancellationToken ct) =>
        PublishFileAsync(meeting, destination, async temporary =>
        {
            await using var input = File.OpenRead(source);
            await using var output = File.Create(temporary);
            await input.CopyToAsync(output, ct).ConfigureAwait(false);
        }, ct);

    private async Task PublishFileAsync(Meeting meeting, string destination, Func<string, Task> write, CancellationToken ct)
    {
        var target = Path.GetFullPath(destination);
        var source = Path.TrimEndingDirectorySeparator(Folder(meeting)) + Path.DirectorySeparatorChar;
        if (target.StartsWith(source, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a destination outside the meeting audio folder.");
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await write(temporary).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, target, true);
        }
        finally { File.Delete(temporary); }
    }
}
