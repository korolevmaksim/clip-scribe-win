using System.Text.Json;
using System.Threading.Channels;

namespace ClipScribe.Core;

internal sealed class Diagnostics : IAsyncDisposable
{
    private sealed record Event(DateTimeOffset Time, string Name, Guid? Meeting, Guid? Live, int? Code);
    private readonly Guid run = Guid.NewGuid();
    private readonly string folder;
    private readonly Channel<Event> queue = Channel.CreateBounded<Event>(new BoundedChannelOptions(256)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Task worker;

    public Diagnostics(LocalFiles files)
    {
        folder = Path.Combine(files.Root, "Diagnostics");
        worker = Task.Run(WriteAsync);
    }

    public void Write(string name, Guid? meeting = null, Guid? live = null, int? code = null) =>
        queue.Writer.TryWrite(new Event(DateTimeOffset.UtcNow, name, meeting, live, code));

    private async Task WriteAsync()
    {
        string path = "";
        DateOnly date = default;
        await foreach (var item in queue.Reader.ReadAllAsync())
        {
            try
            {
                Directory.CreateDirectory(folder);
                var day = DateOnly.FromDateTime(item.Time.UtcDateTime);
                if (date != day || path.Length == 0 || new FileInfo(path).Exists && new FileInfo(path).Length >= 1_048_576)
                {
                    date = day;
                    path = Path.Combine(folder, $"{item.Time:yyyyMMddTHHmmssfffffff}-{Guid.NewGuid():N}.jsonl");
                    Trim();
                }
                var json = JsonSerializer.Serialize(new
                {
                    schema = 1, run, time = item.Time, name = item.Name, meeting = item.Meeting,
                    live = item.Live, code = item.Code, os = Environment.OSVersion.Version.ToString()
                });
                await File.AppendAllTextAsync(path, json + "\n");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private void Trim()
    {
        var files = new DirectoryInfo(folder).GetFiles("*.jsonl").Where(file => file.Name.Length == 61 &&
            Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name).Split('-').Last(), "N", out _) &&
            (file.Attributes & FileAttributes.ReparsePoint) == 0).OrderByDescending(file => file.Name).ToArray();
        foreach (var file in files.Where((file, index) => index >= 19 || file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-30))) file.Delete();
    }

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        try { await worker.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { }
    }
}
