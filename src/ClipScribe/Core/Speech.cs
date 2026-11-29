using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace ClipScribe.Core;

internal sealed record SpeechAudio(byte[] Data, bool Wav);

internal sealed partial class ProviderClient
{
    public async Task<SpeechAudio> SpeechAsync(ModelRoute route, SpeechPreferences settings, string text, CancellationToken ct)
    {
        route = route.Resolve(Job.Speech);
        var service = route.Service;
        var voice = Optional(settings.Voice) ?? service.DefaultVoice();
        var language = Optional(settings.Language);
        var style = Optional(settings.Style);
        var speed = Math.Clamp(settings.Speed, .5, 2);
        var timeout = Math.Clamp(settings.TimeoutSeconds, 10, 900);
        var styledText = $"{style}\n\nRead the text below exactly as written.\n\n{text}";
        if (service == Service.Google)
        {
            using var request = Request(service, HttpMethod.Post, "/interactions", Body(new
            {
                model = route.Model, input = styledText,
                response_format = new { type = "audio" },
                generation_config = new { speech_config = new[] { new { voice } } }
            }));
            request.Headers.Add("Api-Revision", "2026-05-20");
            var json = await SendJsonAsync(service, request, ct, timeout).ConfigureAwait(false);
            var audio = Elements(At(json, "steps")).Where(step => Str(At(step, "type")) == "model_output")
                .SelectMany(step => Elements(At(step, "content"))).FirstOrDefault(part => Str(At(part, "type")) == "audio");
            var encoded = Str(At(audio, "data")) ?? throw new ProviderException("Google did not return speech audio.");
            var data = Convert.FromBase64String(encoded);
            var mime = Str(At(audio, "mime_type")) ?? "";
            if (mime.Contains("wav", StringComparison.OrdinalIgnoreCase)) return new SpeechAudio(data, true);
            if (mime.Contains("mp3") || mime.Contains("mpeg")) return new SpeechAudio(data, false);
            var sampleRate = (int)Number(At(audio, "sample_rate"));
            var channels = (int)Number(At(audio, "channels"));
            return new SpeechAudio(WrapPcm(data, sampleRate is >= 8000 and <= 192000 ? sampleRate : 24000, channels is 1 or 2 ? channels : 1), true);
        }

        HttpRequestMessage CreateRequest()
        {
            if (service == Service.XAI)
                return Request(service, HttpMethod.Post, "/tts", Body(new
                { text, voice_id = voice, language = language ?? "auto", speed, output_format = new { codec = "mp3" } }));
            if (service == Service.ElevenLabs)
                return Request(service, HttpMethod.Post, "/text-to-speech/" + Uri.EscapeDataString(voice) + "?output_format=mp3_44100_128",
                    Body(new { text, model_id = route.Model, language_code = language, voice_settings = new { speed } }));
            if (service == Service.OpenRouter)
            {
                var options = route.Model.StartsWith("openai/") && style is not null ? new { options = new { openai = new { instructions = style } } } : null;
                return Request(service, HttpMethod.Post, "/audio/speech", Body(new
                {
                    model = route.Model, input = route.Model.StartsWith("google/") ? styledText : text,
                    voice, response_format = "mp3", speed, provider = options
                }));
            }
            var body = Body(new { model = route.Model, input = text, voice, response_format = "mp3", speed, instructions = style });
            if (service == Service.OpenAI) return Request(service, HttpMethod.Post, "/audio/speech", body);
            if (!Uri.TryCreate(settings.BaseUrl.Trim().TrimEnd('/') + "/" + settings.SpeechPath.TrimStart('/'), UriKind.Absolute, out var uri) ||
                !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) || uri.UserInfo.Length != 0)
            {
                body.Dispose();
                throw new ProviderException("Enter an HTTPS URL or a local HTTP endpoint in Read aloud.");
            }
            var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = body };
            if (Optional(getKey(service)) is { } key) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            return request;
        }

        using var speech = CreateRequest();
        using var response = await SendAsync(service, speech, ct, timeout).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var type = response.Content.Headers.ContentType?.MediaType ?? "";
        if (bytes.Length == 0 || type.Contains("json", StringComparison.OrdinalIgnoreCase))
            throw new ProviderException($"{service.Name()} did not return speech audio.");
        return new SpeechAudio(bytes, type.Contains("wav", StringComparison.OrdinalIgnoreCase) || bytes.AsSpan().StartsWith("RIFF"u8));
    }

    private static byte[] WrapPcm(byte[] data, int rate, int channels)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII);
        writer.Write("RIFF"u8);
        writer.Write(36 + data.Length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(rate);
        writer.Write(rate * channels * 2);
        writer.Write((short)(channels * 2));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(data.Length);
        writer.Write(data);
        return stream.ToArray();
    }
}

internal static partial class SpeechText
{
    public static IEnumerable<string> Chunks(string text, SpeechPreferences settings)
    {
        if (settings.StripMarkdown)
        {
            text = MarkdownLink().Replace(text, "$1");
            text = MarkdownDecoration().Replace(text, "").Replace("`", "");
        }
        text = text.Trim();
        var maximum = Math.Clamp(settings.ChunkSize, 100, 3000);
        while (text.Length > maximum)
        {
            var end = text.AsSpan(0, maximum).LastIndexOfAny('.', '!', '?') + 1;
            if (end < maximum / 3) end = text.AsSpan(0, maximum).LastIndexOfAny(' ', '\n', '\t');
            if (end <= 0) end = maximum;
            if (char.IsHighSurrogate(text[end - 1])) end--;
            yield return text[..end].Trim();
            text = text[end..].TrimStart();
        }
        if (text.Length > 0) yield return text;
    }

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]*\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"(?m)^\s*(?:#{1,6}|>|\*|-)\s+|\*\*|__")]
    private static partial Regex MarkdownDecoration();
}
