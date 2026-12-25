using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>What the file says about how it was generated. Nothing here is checked.</summary>
internal sealed record AiGenerationMetadata(IReadOnlyList<GenerationFact> Facts, string? DigitalSourceType);

/// <summary>
/// Reads the text that image generators leave in a file. Stable Diffusion WebUI writes one block of
/// text, into the "parameters" text of a PNG or the EXIF comment of other formats. ComfyUI writes
/// its node graph as JSON, into the "prompt" and "workflow" text of a PNG or the camera tags of a
/// WebP. The IPTC fields for AI images come from the XMP data.
/// </summary>
internal static partial class AiGenerationMetadataReader
{
    private const int MaxShownBytes = 256 * 1024;
    private const int MaxTextBytes = 16 * 1024 * 1024;
    private const int MaxPngChunks = 1_000_000;
    private const int MaxGraphDepth = 200;
    private const string WebUiKeyword = "parameters";
    private const string GraphKeyword = "prompt";
    private const string WorkflowKeyword = "workflow";
    private const string XmpKeyword = "XML:com.adobe.xmp";

    private static readonly XNamespace IptcExtension = "http://iptc.org/std/Iptc4xmpExt/2008-02-29/";
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // What the common nodes keep in each of their boxes. The workflow lists the values without names.
    private static readonly Dictionary<string, string[]> WidgetNames = new(StringComparer.Ordinal)
    {
        ["KSampler"] = ["seed", "", "steps", "", "sampler_name"],
        ["KSamplerAdvanced"] = ["", "noise_seed", "", "steps", "", "sampler_name"],
        ["SamplerCustom"] = ["", "noise_seed"],
        ["RandomNoise"] = ["noise_seed"],
        ["KSamplerSelect"] = ["sampler_name"],
        ["BasicScheduler"] = ["", "steps"],
        ["CheckpointLoaderSimple"] = ["ckpt_name"],
        ["UNETLoader"] = ["unet_name"],
        ["CLIPTextEncode"] = ["text"],
        ["CLIPTextEncodeFlux"] = ["clip_l", "t5xxl"],
        ["PrimitiveStringMultiline"] = ["value"]
    };

    private static readonly string[] PromptNames = ["text", "text_g", "text_l", "clip_g", "clip_l", "t5xxl", "prompt"];
    private static readonly string[] PlainValueNames = ["value", "text", "string", "int", "seed"];

    public static bool IsGraphTag(string? tag)
        => tag is not null && (tag.StartsWith("prompt:{", StringComparison.Ordinal) || tag.StartsWith("workflow:{", StringComparison.Ordinal));

    /// <summary><paramref name="header"/> is the pinged file. A WebP gets the tags that a ping leaves out.</summary>
    public static AiGenerationMetadata Read(string path, IMagickImage<float> header)
    {
        if (header.Format == MagickFormat.WebP)
            CodecMetadata.Restore(path, [header]);

        var text = header.Format == MagickFormat.Png ? ReadPngText(path) : [];
        var details = ReadWebUi(text.GetValueOrDefault(WebUiKeyword))
            ?? ReadGraph(text.GetValueOrDefault(GraphKeyword))
            ?? ReadGraph(text.GetValueOrDefault(WorkflowKeyword))
            ?? ReadExif(header.GetExifProfile())
            ?? ReadUnknown(text);
        var facts = new List<GenerationFact>();
        if (details is not null)
        {
            AddFact(facts, Strings.MetadataGenerationPrompt, details.Prompt);
            AddFact(facts, Strings.MetadataGenerationNegativePrompt, details.NegativePrompt);
            AddFact(facts, Strings.MetadataGenerationModel, details.Model);
            AddFact(facts, Strings.MetadataGenerationSeed, details.Seed);
            AddFact(facts, Strings.MetadataGenerationSteps, details.Steps);
            AddFact(facts, Strings.MetadataGenerationSampler, details.Sampler);
            AddFact(facts, Strings.MetadataGenerationOther, details.Other);
        }

        var packets = LoadXmp(header, text.GetValueOrDefault(XmpKeyword));
        AddFact(facts, Strings.MetadataGenerationSystem, string.Join(' ', new[] { FindXmp(packets, "AISystemUsed"), FindXmp(packets, "AISystemVersionUsed") }.OfType<string>()));
        AddFact(facts, Strings.MetadataGenerationPromptInformation, FindXmp(packets, "AIPromptInformation"));
        AddFact(facts, Strings.MetadataGenerationPromptWriter, FindXmp(packets, "AIPromptWriterName"));
        return new AiGenerationMetadata(facts, FormatSourceType(FindXmp(packets, "DigitalSourceType")));
    }

    private static void AddFact(List<GenerationFact> facts, string label, string? value)
    {
        if (Clean(value) is not { } text)
            return;

        if (Encoding.UTF8.GetByteCount(text) <= MaxShownBytes)
        {
            facts.Add(new GenerationFact(label, text));
            return;
        }

        // Stops at the last whole character that fits.
        Encoding.UTF8.GetEncoder().Convert(text, new byte[MaxShownBytes], flush: false, out var length, out _, out _);
        facts.Add(new GenerationFact(label, text[..length], IsTruncated: true));
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        value = value.ReplaceLineEndings("\n");
        var text = string.Create(value.Length, value, static (buffer, source) =>
        {
            for (var i = 0; i < source.Length; i++)
                buffer[i] = char.IsControl(source[i]) && source[i] is not ('\n' or '\t') ? ' ' : source[i];
        }).Trim();
        return text.Length == 0 ? null : text;
    }

    // ---- Where the text is kept ----

    private static Dictionary<string, string> ReadPngText(string path)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        using var stream = MagickSafeReader.OpenSharedRead(path);
        Span<byte> chunk = stackalloc byte[8];
        stream.Position = 8;
        for (var count = 0; count < MaxPngChunks && stream.ReadAtLeast(chunk, chunk.Length, throwOnEndOfStream: false) == chunk.Length; count++)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(chunk);
            var next = stream.Position + size + 4;
            if (next > stream.Length)
                break;

            var type = chunk[4..];
            if (type.SequenceEqual("tEXt"u8) || type.SequenceEqual("zTXt"u8) || type.SequenceEqual("iTXt"u8))
            {
                var kind = (char)type[0];
                var data = new byte[Math.Min(size, MaxTextBytes)];
                stream.ReadExactly(data);
                // The first chunk of a keyword wins, so a repeat is skipped before it is unpacked.
                if (UnpackPngText(kind, data, found.ContainsKey) is var (keyword, text))
                    found.TryAdd(keyword, text);
            }

            stream.Position = next;
        }

        return found;
    }

    private static (string Keyword, string Text)? UnpackPngText(char kind, byte[] data, Func<string, bool> isKnown)
    {
        var start = data.AsSpan().IndexOf((byte)0) + 1;
        if (start == 0)
            return null;

        var keyword = Encoding.Latin1.GetString(data, 0, start - 1);
        if (keyword is not (WebUiKeyword or GraphKeyword or WorkflowKeyword or XmpKeyword) || isKnown(keyword))
            return null;

        var packed = kind == 'z';
        if (kind == 'z')
        {
            start++;
        }
        else if (kind == 'i')
        {
            // Two flags, a language and a translated keyword come first.
            packed = start < data.Length && data[start] == 1;
            start += 2;
            for (var i = 0; i < 2; i++)
            {
                var length = start <= data.Length ? data.AsSpan(start).IndexOf((byte)0) : -1;
                if (length < 0)
                    return null;
                start += length + 1;
            }
        }

        if (start > data.Length)
            return null;

        var bytes = packed ? Inflate(data, start) : data[start..];
        return bytes is null ? null : (keyword, DecodeText(bytes));
    }

    private static byte[]? Inflate(byte[] data, int start)
    {
        using var packed = new ZLibStream(new MemoryStream(data, start, data.Length - start), CompressionMode.Decompress);
        using var text = new MemoryStream();
        var buffer = new byte[81920];
        try
        {
            while (text.Length < MaxTextBytes && packed.Read(buffer) is var read and > 0)
                text.Write(buffer, 0, read);
        }
        catch (InvalidDataException)
        {
            // Damaged data is unreadable for every other program too.
            return null;
        }

        return text.ToArray();
    }

    // The older text chunks are meant to be Latin-1, but some programs put UTF-8 in them.
    private static string DecodeText(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    private static Details? ReadExif(IExifProfile? exif)
    {
        if (exif is null)
            return null;

        if (exif.GetValue(ExifTag.UserComment)?.Value is { Length: > 8 } comment)
        {
            // The first 8 bytes name the encoding. Programs disagree on the byte order of Unicode, so
            // the one that makes sense wins.
            var text = comment.AsSpan(8);
            string[] readings = comment.AsSpan().StartsWith("UNICODE\0"u8)
                ? [Encoding.BigEndianUnicode.GetString(text), Encoding.Unicode.GetString(text)]
                : [DecodeText(comment.AsSpan().StartsWith("ASCII\0\0\0"u8) || comment[0] == 0 ? text : comment)];
            foreach (var reading in readings.Select(reading => reading.Trim('\uFEFF', '\0', ' ')))
            {
                var details = reading.StartsWith('{') ? ReadGraph(reading) : ReadWebUi(reading, needsSettings: true);
                if (details is not null)
                    return details;
            }
        }

        foreach (var tag in new[] { exif.GetValue(ExifTag.Model)?.Value, exif.GetValue(ExifTag.Make)?.Value })
        {
            if (IsGraphTag(tag) && ReadGraph(tag![(tag!.IndexOf(':') + 1)..].TrimEnd('\0')) is { } details)
                return details;
        }

        return null;
    }

    private static Details? ReadUnknown(Dictionary<string, string> text)
    {
        foreach (var keyword in new[] { WebUiKeyword, GraphKeyword, WorkflowKeyword })
        {
            if (Clean(text.GetValueOrDefault(keyword)) is { } raw)
                return new Details { Other = raw };
        }

        return null;
    }

    // ---- Stable Diffusion WebUI ----

    /// <summary>The prompt, then the negative prompt, then one line of settings that starts with the steps.</summary>
    private static Details? ReadWebUi(string? text, bool needsSettings = false)
    {
        text = text?.ReplaceLineEndings("\n").Trim();
        if (string.IsNullOrEmpty(text) || text[0] == '{')
            return null;

        // The added line break makes the first line match like any other, and keeps the positions right.
        var settingsStart = ("\n" + text).LastIndexOf("\nSteps:", StringComparison.Ordinal);
        if (settingsStart < 0 && needsSettings)
            return null;

        var settings = settingsStart < 0 ? [] : ReadSettings(text[settingsStart..].Split('\n', 2)[0]);
        var prompt = settingsStart < 0 ? text : text[..settingsStart];
        string? negative = null;
        const string marker = "Negative prompt:";
        if (("\n" + prompt).IndexOf("\n" + marker, StringComparison.Ordinal) is var negativeStart and >= 0)
        {
            negative = prompt[(negativeStart + marker.Length)..];
            prompt = prompt[..negativeStart];
        }

        return new Details
        {
            Prompt = prompt,
            NegativePrompt = negative,
            Model = settings.GetValueOrDefault("Model") ?? settings.GetValueOrDefault("Model hash"),
            Seed = settings.GetValueOrDefault("Seed"),
            Steps = settings.GetValueOrDefault("Steps"),
            Sampler = settings.GetValueOrDefault("Sampler")
        };
    }

    /// <summary>Reads "Name: value, Name: value". A value with a comma in it stands in quotes.</summary>
    private static Dictionary<string, string> ReadSettings(string line)
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var at = 0; line.IndexOf(':', at) is var colon and >= 0;)
        {
            var name = line[at..colon];
            name = name[(name.LastIndexOf(',') + 1)..].Trim();
            var start = colon + 1;
            while (start < line.Length && line[start] == ' ')
                start++;

            string value;
            if (start < line.Length && line[start] == '"' && FindClosingQuote(line, start) is var quote and > 0)
            {
                value = Unquote(line[start..(quote + 1)]);
                at = quote + 1;
            }
            else
            {
                at = line.IndexOf(',', start) is var comma and >= 0 ? comma : line.Length;
                value = line[start..at].Trim();
            }

            if (name.Length > 0)
                settings.TryAdd(name, value);
        }

        return settings;
    }

    private static int FindClosingQuote(string line, int start)
    {
        for (var i = start + 1; i < line.Length; i++)
        {
            if (line[i] == '\\')
                i++;
            else if (line[i] == '"')
                return i;
        }

        return -1;
    }

    private static string Unquote(string quoted)
    {
        try
        {
            return JsonSerializer.Deserialize<string>(quoted) ?? "";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return quoted.Trim('"');
        }
    }

    // ---- ComfyUI ----

    private static Details? ReadGraph(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var document = ParseJson(json);
            var nodes = ReadNodes(document.RootElement);
            if (FindSampler(nodes) is not { } sampler)
                return null;

            var details = new Details
            {
                Prompt = FindPrompt(nodes, sampler, "positive"),
                NegativePrompt = FindPrompt(nodes, sampler, "negative"),
                Model = FindValue(nodes, sampler, "ckpt_name", "unet_name"),
                Seed = FindValue(nodes, sampler, "seed", "noise_seed"),
                Steps = FindValue(nodes, sampler, "steps"),
                Sampler = FindValue(nodes, sampler, "sampler_name")
            };
            return details == new Details() ? null : details;
        }
        catch (Exception ex) when (ex is JsonException or RegexMatchTimeoutException or InvalidOperationException)
        {
            // Text with half a character in it is valid JSON, but reading it throws the last of these.
            return null;
        }
    }

    private static JsonDocument ParseJson(string json)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            // Python writes NaN, which isn't JSON, and ComfyUI uses it for nodes that always run again.
            return JsonDocument.Parse(StringOrNotANumber().Replace(json, match => match.ValueSpan[0] == '"' ? match.Value : "null"));
        }
    }

    [GeneratedRegex("\"(?>[^\"\\\\]+|\\\\.)*\"|-?(?:NaN|Infinity)", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex StringOrNotANumber();

    /// <summary>Brings both layouts of the graph into one.</summary>
    private static Dictionary<string, Node> ReadNodes(JsonElement root)
    {
        var nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object)
            return nodes;

        if (root.TryGetProperty("nodes", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            ReadWorkflowNodes(root, list, nodes);
            return nodes;
        }

        foreach (var entry in root.EnumerateObject())
        {
            if (Get(entry.Value, "inputs") is not { ValueKind: JsonValueKind.Object } inputs)
                continue;

            var node = nodes[entry.Name] = new Node(ReadScalar(Get(entry.Value, "class_type")));
            foreach (var input in inputs.EnumerateObject())
            {
                // A link is the number of another node and which of its outputs is used.
                node.Inputs[input.Name] = input.Value.ValueKind == JsonValueKind.Array && input.Value.GetArrayLength() == 2
                    ? new Input(null, ReadScalar(input.Value[0]))
                    : new Input(ReadScalar(input.Value), null);
            }
        }

        return nodes;
    }

    private static void ReadWorkflowNodes(JsonElement root, JsonElement list, Dictionary<string, Node> nodes)
    {
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var link in Items(Get(root, "links")))
        {
            if (link.ValueKind == JsonValueKind.Array && link.GetArrayLength() >= 2 &&
                ReadScalar(link[0]) is { } id && ReadScalar(link[1]) is { } source)
                sources[id] = source;
        }

        foreach (var item in list.EnumerateArray())
        {
            if (ReadScalar(Get(item, "id")) is not { } id)
                continue;

            var node = nodes[id] = new Node(ReadScalar(Get(item, "type")));
            if (node.Type is not null && WidgetNames.TryGetValue(node.Type, out var names))
            {
                foreach (var (name, value) in names.Zip(Items(Get(item, "widgets_values"))))
                    node.Inputs[name] = new Input(ReadScalar(value), null);
            }

            foreach (var input in Items(Get(item, "inputs")))
            {
                if (ReadScalar(Get(input, "name")) is { } name && ReadScalar(Get(input, "link")) is { } link && sources.TryGetValue(link, out var source))
                    node.Inputs[name] = new Input(null, source);
            }
        }
    }

    private static JsonElement? Get(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;

    private static IEnumerable<JsonElement> Items(JsonElement? list)
        => list is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    private static string? ReadScalar(JsonElement? element) => element?.ValueKind switch
    {
        JsonValueKind.String => element.Value.GetString(),
        JsonValueKind.Number => element.Value.GetRawText(),
        _ => null
    };

    /// <summary>The sampler that drew the picture. Later ones only refine what an earlier one made.</summary>
    private static Node? FindSampler(Dictionary<string, Node> nodes)
    {
        var sampler = nodes.Values.FirstOrDefault(IsSampler);
        for (var depth = 0; sampler is not null && depth < MaxGraphDepth; depth++)
        {
            if (WalkBack(nodes, sampler).Skip(1).FirstOrDefault(IsSampler) is not { } earlier)
                break;
            sampler = earlier;
        }

        return sampler;

        static bool IsSampler(Node node)
            => node.Inputs.ContainsKey("latent_image") && (node.Inputs.ContainsKey("positive") || node.Inputs.ContainsKey("guider"));
    }

    /// <summary>The node itself, then everything that feeds into it, nearest first.</summary>
    private static IEnumerable<Node> WalkBack(Dictionary<string, Node> nodes, Node start)
    {
        var seen = new HashSet<Node> { start };
        var queue = new Queue<Node>(seen);
        while (queue.TryDequeue(out var node))
        {
            yield return node;
            foreach (var input in node.Inputs.Values)
            {
                if (FindSource(nodes, input) is { } source && seen.Add(source))
                    queue.Enqueue(source);
            }
        }
    }

    private static Node? FindSource(Dictionary<string, Node> nodes, Input input)
        => input.Source is null ? null : nodes.GetValueOrDefault(input.Source);

    private static string? FindValue(Dictionary<string, Node> nodes, Node start, params string[] names)
        => WalkBack(nodes, start)
            .SelectMany(node => names.Select(name => ReadInput(nodes, node.Inputs.GetValueOrDefault(name))))
            .FirstOrDefault(value => value is not null);

    /// <summary>A value typed into the node itself, or into one of the small nodes that only hold a value.</summary>
    private static string? ReadInput(Dictionary<string, Node> nodes, Input input)
    {
        for (var depth = 0; depth < MaxGraphDepth; depth++)
        {
            if (!string.IsNullOrWhiteSpace(input.Value))
                return input.Value;
            if (FindSource(nodes, input) is not { } source)
                return null;

            input = PlainValueNames.Select(name => source.Inputs.GetValueOrDefault(name)).FirstOrDefault(candidate => candidate != default);
        }

        return null;
    }

    private static string? FindPrompt(Dictionary<string, Node> nodes, Node sampler, string role)
    {
        var texts = new List<string>();
        var seen = new HashSet<Node>();
        if (FindSource(nodes, sampler.Inputs.GetValueOrDefault("guider")) is { } guider)
            Collect(guider.Inputs.GetValueOrDefault(role == "positive" && !guider.Inputs.ContainsKey(role) ? "conditioning" : role), 0);
        else
            Collect(sampler.Inputs.GetValueOrDefault(role), 0);
        return texts.Count == 0 ? null : string.Join('\n', texts.Distinct());

        void Collect(Input input, int depth)
        {
            // The last kind empties the prompt it's given.
            if (depth > MaxGraphDepth || FindSource(nodes, input) is not { } node || !seen.Add(node) || node.Type == "ConditioningZeroOut")
                return;

            var found = PromptNames.Select(name => ReadInput(nodes, node.Inputs.GetValueOrDefault(name))).OfType<string>().ToList();
            texts.AddRange(found);
            if (found.Count > 0)
                return;

            // Some nodes pass both prompts through.
            foreach (var next in node.Inputs.TryGetValue(role, out var named) ? [named] : node.Inputs.Values.ToArray())
                Collect(next, depth + 1);
        }
    }

    // ---- IPTC ----

    private static List<XDocument> LoadXmp(IMagickImage<float> header, string? pngPacket)
    {
        byte[]?[] packets =
        [
            header.GetProfile("xmp")?.ToByteArray() ?? (pngPacket is null ? null : Encoding.UTF8.GetBytes(pngPacket)),
            JpegMetadataSegments.GetExtendedXmp(header)
        ];
        var documents = new List<XDocument>();
        foreach (var packet in packets.OfType<byte[]>())
        {
            try
            {
                using var stream = new MemoryStream(packet, 0, packet.AsSpan().TrimEnd((byte)0).Length);
                documents.Add(BoundedXmlReader.Load(stream));
            }
            catch (Exception ex) when (ex is XmlException or InvalidDataException)
            {
                // The other details are still worth showing.
            }
        }

        return documents;
    }

    private static string? FindXmp(List<XDocument> packets, string name)
        => packets
            .SelectMany(packet => packet.Descendants())
            .Select(element => element.Name == IptcExtension + name
                ? element.Attribute(Rdf + "resource")?.Value ?? (element.Descendants(Rdf + "li").FirstOrDefault() ?? element).Value
                : element.Attribute(IptcExtension + name)?.Value)
            .Select(Clean)
            .FirstOrDefault(value => value is not null);

    /// <summary>Turns the address of an IPTC source type into its words.</summary>
    private static string? FormatSourceType(string? value)
    {
        if (value is null || !value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            return value;

        var code = value[(value.TrimEnd('/').LastIndexOf('/') + 1)..].TrimEnd('/');
        var words = WordStart().Replace(code, " ").ToLowerInvariant();
        return words.Length == 0 ? value : char.ToUpperInvariant(words[0]) + words[1..];
    }

    [GeneratedRegex("(?<=[a-z])(?=[A-Z])")]
    private static partial Regex WordStart();

    private sealed class Node(string? type)
    {
        public string? Type { get; } = type;
        public Dictionary<string, Input> Inputs { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>A value typed into a node, or the number of the node it comes from.</summary>
    private readonly record struct Input(string? Value, string? Source);

    private sealed record Details
    {
        public string? Prompt { get; init; }
        public string? NegativePrompt { get; init; }
        public string? Model { get; init; }
        public string? Seed { get; init; }
        public string? Steps { get; init; }
        public string? Sampler { get; init; }
        public string? Other { get; init; }
    }
}
