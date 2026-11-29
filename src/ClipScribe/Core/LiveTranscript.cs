using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ClipScribe.Core;

internal sealed record LiveRoute(Service Service = Service.Mistral, string Model = "")
{
    public static readonly Service[] Services = [Service.Mistral, Service.OpenAI, Service.XAI];
    public string ModelId => string.IsNullOrWhiteSpace(Model) ? DefaultModel(Service) : Model.Trim();

    public static string DefaultModel(Service service) => service switch
    {
        Service.Mistral => "voxtral-mini-transcribe-realtime-2602",
        Service.OpenAI => "gpt-live-transcribe",
        Service.XAI => "grok-voice-transcribe-2.0",
        _ => throw new NotSupportedException("This service does not support live text.")
    };

    public Uri Endpoint(bool removeFillers) => Service switch
    {
        Service.Mistral => new("wss://api.mistral.ai/v1/audio/transcriptions/realtime?model=" + Uri.EscapeDataString(ModelId)),
        Service.OpenAI => new("wss://api.openai.com/v1/realtime?intent=transcription"),
        Service.XAI => new("wss://api.x.ai/v1/stt?sample_rate=16000&encoding=pcm&interim_results=true&filler_words=" +
            (removeFillers ? "false" : "true") + "&model=" + Uri.EscapeDataString(ModelId)),
        _ => throw new NotSupportedException("This service does not support live text.")
    };

    public object Setup() => Service == Service.OpenAI
        ? new { type = "session.update", session = new { type = "transcription", audio = new { input = new
        {
            format = new { type = "audio/pcm", rate = 24000 },
            transcription = new { model = ModelId, delay = "low" }, turn_detection = (object?)null
        } } } }
        : new { type = "session.update", session = new
        {
            audio_format = new { encoding = "pcm_s16le", sample_rate = 16000 }, target_streaming_delay_ms = 480
        } };
}

internal sealed record LiveDraft(Guid Id, DateTimeOffset Started, LiveRoute Route, string Text, string? Interruption = null);

internal sealed class LiveText
{
    private sealed record Turn(string Id, string? Previous, string Text, bool Complete);
    private sealed record Chunk(double Start, double End, string Text);

    private readonly List<Turn> turns = [];
    private readonly List<Chunk> committed = [];
    private string text = "";
    public int Completed => turns.Count(turn => turn.Complete);

    public string Display(Service service)
    {
        if (service != Service.OpenAI) return text;
        var ordered = new List<Turn>();
        var emitted = new HashSet<string>();
        var ids = turns.Select(turn => turn.Id).ToHashSet(StringComparer.Ordinal);
        var successors = turns.Where(turn => turn.Previous is not null).ToLookup(turn => turn.Previous!);
        foreach (var start in turns.Where(turn => turn.Previous is null || !ids.Contains(turn.Previous)))
        {
            var pending = new Stack<Turn>();
            pending.Push(start);
            while (pending.TryPop(out var turn))
            {
                if (!emitted.Add(turn.Id)) continue;
                ordered.Add(turn);
                foreach (var child in successors[turn.Id].Reverse()) pending.Push(child);
            }
        }
        ordered.AddRange(turns.Where(turn => emitted.Add(turn.Id)));
        return string.Join("\n\n", ordered.Where(turn => turn.Text.Length != 0).Select(turn => turn.Text));
    }

    public bool Apply(Service service, JsonElement message)
    {
        var type = Read(message, "type");
        if (type is "error" or "conversation.item.input_audio_transcription.failed")
            throw new ProviderException("The live transcription service rejected the request. Local recording continues.");
        if (service == Service.OpenAI)
        {
            if (type is not ("input_audio_buffer.committed" or "conversation.item.input_audio_transcription.delta" or
                "conversation.item.input_audio_transcription.completed")) return false;
            var id = Read(message, "item_id") ?? throw new ProviderException("Live text returned an invalid turn.");
            var index = turns.FindIndex(turn => turn.Id == id);
            if (index < 0) { index = turns.Count; turns.Add(new Turn(id, null, "", false)); }
            var turn = turns[index];
            turns[index] = type switch
            {
                "input_audio_buffer.committed" => turn with { Previous = Read(message, "previous_item_id") },
                "conversation.item.input_audio_transcription.delta" when !turn.Complete =>
                    turn with { Text = turn.Text + Read(message, "delta") },
                "conversation.item.input_audio_transcription.completed" =>
                    turn with { Text = Read(message, "transcript") ?? turn.Text, Complete = true },
                _ => turn
            };
        }
        else if (service == Service.Mistral)
        {
            if (type == "transcription.text.delta") text += Read(message, "text");
            else if (type == "transcription.done") text = Read(message, "text") ?? text;
            else return false;
        }
        else if (type == "transcript.done") text = Read(message, "text") ?? text;
        else if (type == "transcript.partial")
        {
            var start = Number(message, "start");
            var duration = Number(message, "duration");
            if (!double.IsFinite(start) || !double.IsFinite(duration) || start < 0 || duration < 0)
                throw new ProviderException("Live text returned invalid audio timestamps.");
            var end = start + duration;
            var visible = committed.Where(item => item.End <= start + .000001 && item.Start < start).ToList();
            visible.Add(new Chunk(start, end, Read(message, "text") ?? ""));
            visible.AddRange(committed.Where(item => item.Start >= end && item.Start > start));
            text = string.Join(" ", visible.Where(item => item.Text.Length > 0).Select(item => item.Text));
            if (message.TryGetProperty("is_final", out var isFinal) && isFinal.ValueKind == JsonValueKind.True)
            {
                committed.Clear();
                committed.AddRange(visible);
            }
        }
        else return false;

        if (text.Length + turns.Sum(turn => turn.Text.Length) > 500_000 || turns.Count + committed.Count > 10_000)
            throw new ProviderException("This live draft reached its size limit. Local recording continues.");
        return true;
    }

    internal static string? Read(JsonElement json, string key) => json.ValueKind == JsonValueKind.Object &&
        json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double Number(JsonElement json, string key) =>
        json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var result) ? result : double.NaN;
}

internal sealed class LiveConnection(LiveRoute route, string key, bool removeFillers, LiveAudio audio)
{
    private readonly LiveText text = new();
    private readonly object sync = new();
    private int expectedTurns;
    private volatile bool sendingDone;

    public async Task RunAsync(Func<string, Task> publish, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
        using (var setup = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            setup.CancelAfter(TimeSpan.FromSeconds(10));
            await socket.ConnectAsync(route.Endpoint(removeFillers), setup.Token);
            await WaitForAsync(socket, route.Service == Service.XAI ? "transcript.created" : "session.created", setup.Token);
            if (route.Service != Service.XAI)
            {
                await SendJsonAsync(socket, route.Setup(), setup.Token);
                await WaitForAsync(socket, "session.updated", setup.Token);
            }
        }

        using var operations = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reading = ReadAsync(socket, publish, operations.Token);
        var sending = WriteAsync(socket, operations.Token);
        try
        {
            if (await Task.WhenAny(reading, sending) == reading && !sendingDone)
            {
                await reading;
                throw new WebSocketException("The live service disconnected.");
            }
            await sending;
            if (route.Service == Service.OpenAI)
            {
                using var drain = CancellationTokenSource.CreateLinkedTokenSource(ct);
                drain.CancelAfter(TimeSpan.FromSeconds(5));
                while (true)
                {
                    lock (sync) { if (text.Completed >= expectedTurns) break; }
                    if (reading.IsCompleted) { await reading; break; }
                    await Task.Delay(50, drain.Token);
                }
            }
            else await reading.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            operations.Cancel();
            socket.Abort();
            // Observe teardown exceptions without overriding the original failure.
            try { await Task.WhenAll(reading, sending); } catch (Exception) { }
        }
    }

    private async Task ReadAsync(ClientWebSocket socket, Func<string, Task> publish, CancellationToken ct)
    {
        while (true)
        {
            var message = await ReceiveAsync(socket, ct);
            string? updated;
            lock (sync) updated = text.Apply(route.Service, message) ? text.Display(route.Service) : null;
            if (updated is not null) await publish(updated);
            if (LiveText.Read(message, "type") is "transcript.done" or "transcription.done") return;
        }
    }

    private async Task WriteAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var turnBytes = 0;
        await foreach (var pcm in audio.ReadAsync(route.Service == Service.OpenAI ? 24000 : 16000, ct))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            if (route.Service == Service.XAI)
                await socket.SendAsync(pcm.AsMemory(), WebSocketMessageType.Binary, true, timeout.Token);
            else await SendJsonAsync(socket, new
            {
                type = route.Service == Service.OpenAI ? "input_audio_buffer.append" : "input_audio.append",
                audio = Convert.ToBase64String(pcm)
            }, timeout.Token);

            if (route.Service != Service.OpenAI) continue;
            turnBytes += pcm.Length;
            if (turnBytes >= 3 * 48000)
            {
                await CommitAsync(socket, timeout.Token);
                turnBytes = 0;
            }
        }

        sendingDone = true;
        switch (route.Service)
        {
            case Service.OpenAI when turnBytes > 0:
                if (turnBytes < 4800)
                    await SendJsonAsync(socket, new { type = "input_audio_buffer.append", audio = Convert.ToBase64String(new byte[4800 - turnBytes]) }, ct);
                await CommitAsync(socket, ct);
                break;
            case Service.Mistral:
                await SendJsonAsync(socket, new { type = "input_audio.flush" }, ct);
                await SendJsonAsync(socket, new { type = "input_audio.end" }, ct);
                break;
            case Service.XAI:
                await SendJsonAsync(socket, new { type = "audio.done" }, ct);
                break;
        }
    }

    private async Task CommitAsync(ClientWebSocket socket, CancellationToken ct)
    {
        lock (sync) expectedTurns++;
        await SendJsonAsync(socket, new { type = "input_audio_buffer.commit" }, ct);
    }

    private static async Task WaitForAsync(ClientWebSocket socket, string type, CancellationToken ct)
    {
        while (true)
        {
            var message = await ReceiveAsync(socket, ct);
            var actual = LiveText.Read(message, "type");
            if (actual == type) return;
            if (actual == "error") throw new ProviderException("The live service rejected the session. Check the key and model.");
        }
    }

    private static ValueTask SendJsonAsync(ClientWebSocket socket, object payload, CancellationToken ct) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(payload).AsMemory(), WebSocketMessageType.Text, true, ct);

    private static async Task<JsonElement> ReceiveAsync(ClientWebSocket socket, CancellationToken ct)
    {
        using var stream = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (received.MessageType == WebSocketMessageType.Close)
                throw new WebSocketException("The live transcription connection closed.");
            if (received.MessageType != WebSocketMessageType.Text || stream.Length + received.Count > 2_000_000)
                throw new ProviderException("The live service returned an invalid response.");
            stream.Write(buffer, 0, received.Count);
            if (received.EndOfMessage) break;
        }
        stream.Position = 0;
        try
        {
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return doc.RootElement.Clone();
        }
        catch (JsonException) { throw new ProviderException("The live service returned an unreadable response."); }
    }
}

internal sealed class LiveAudio(string microphone, string loopback, long clock)
{
    private double stopAt = double.NaN;
    private volatile bool filesFinal;
    private double Elapsed => Stopwatch.GetElapsedTime(clock).TotalSeconds;
    public void Stop(bool finalized = false)
    {
        if (double.IsNaN(Volatile.Read(ref stopAt))) Volatile.Write(ref stopAt, Elapsed);
        if (finalized) filesFinal = true;
    }

    public async IAsyncEnumerable<byte[]> ReadAsync(int rate, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // Wait for the original WAV writers to checkpoint before reading their headers and PCM.
        const double checkpointAllowance = 1.75;
        const int packetsPerSecond = 5;
        var cursor = (long)Math.Ceiling(Elapsed * packetsPerSecond);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var end = Volatile.Read(ref stopAt);
            var available = filesFinal ? end : Elapsed - checkpointAllowance;
            if (!double.IsNaN(end)) available = Math.Min(available, end);
            var next = cursor + 1;
            if (!double.IsNaN(end) && cursor / (double)packetsPerSecond >= end) yield break;
            if (next / (double)packetsPerSecond > available && (double.IsNaN(end) || available < end))
            {
                if (!double.IsNaN(end) && Elapsed - end > checkpointAllowance + .3) yield break;
                await Task.Delay(70, ct);
                continue;
            }
            var from = cursor / (double)packetsPerSecond;
            var to = double.IsNaN(end) ? next / (double)packetsPerSecond : Math.Min(end, next / (double)packetsPerSecond);
            if (!filesFinal && available - from > 5) throw new ProviderException("Live text fell behind. Local recording continues.");
            yield return MixPacket(microphone, loopback, from, to, rate);
            cursor = next;
        }
    }

    internal static byte[] MixPacket(string microphone, string loopback, double from, double to, int rate)
    {
        var count = (int)Math.Round((to - from) * rate);
        var input = Samples(microphone, from, count, rate);
        var output = Samples(loopback, from, count, rate);
        var bytes = new byte[count * 2];
        for (var index = 0; index < count; index++)
        {
            var mix = Math.Clamp(input[index] + output[index] * .7f, -1f, 1f);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(index * 2, 2), (short)Math.Round(mix * 32767));
        }
        return bytes;
    }

    private static float[] Samples(string path, double from, int count, int rate)
    {
        var result = new float[count];
        if (!File.Exists(path)) return result;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            using var reader = new WaveFileReader(stream);
            var format = reader.WaveFormat;
            var start = (long)(from * format.SampleRate) * format.BlockAlign;
            if (start >= reader.Length) return result;
            reader.Position = start;
            ISampleProvider samples = reader.ToSampleProvider();
            if (format.Channels != 1) samples = new Meetings.MonoSamples(samples);
            if (format.SampleRate != rate) samples = new WdlResamplingSampleProvider(samples, rate);
            samples.Read(result.AsSpan());
            return result;
        }
        catch (FormatException) { return result; }
    }
}
