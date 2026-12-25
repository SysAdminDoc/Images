using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using ImageMagick;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

public sealed class AiGenerationMetadataReaderTests
{
    private const string WebUiText =
        "a red fox in the snow, (detailed fur:1.2)\nsoft morning light\n" +
        "Negative prompt: blurry, low quality\nwatermark\n" +
        "Steps: 28, Sampler: DPM++ 2M Karras, CFG scale: 7, Seed: 1234567890, Size: 512x768, " +
        "Model hash: 6ce0161689, Model: \"fox, v2\", Version: v1.10.1";

    private const string ComfyPrompt =
        """
        {"3":{"class_type":"KSampler","inputs":{"seed":156680208700286,"steps":20,"cfg":8,"sampler_name":"euler","scheduler":"normal","denoise":1,"model":["10",0],"positive":["12",0],"negative":["12",1],"latent_image":["5",0]},"is_changed":[NaN]},
         "4":{"class_type":"CheckpointLoaderSimple","inputs":{"ckpt_name":"castle.safetensors"}},
         "5":{"class_type":"EmptyLatentImage","inputs":{"width":512,"height":512,"batch_size":1}},
         "6":{"class_type":"CLIPTextEncode","inputs":{"text":"a castle on a hill","clip":["10",1]}},
         "7":{"class_type":"CLIPTextEncode","inputs":{"text":["11",0],"clip":["10",1]}},
         "10":{"class_type":"LoraLoader","inputs":{"lora_name":"stone","model":["4",0],"clip":["4",1]}},
         "11":{"class_type":"PrimitiveStringMultiline","inputs":{"value":"text, NaN, watermark"}},
         "12":{"class_type":"ControlNetApplyAdvanced","inputs":{"strength":1,"positive":["6",0],"negative":["7",0]}}}
        """;

    private const string ComfyWorkflow =
        """
        {"last_node_id":9,"nodes":[
          {"id":3,"type":"KSampler","inputs":[{"name":"model","type":"MODEL","link":1},{"name":"positive","type":"CONDITIONING","link":4},{"name":"negative","type":"CONDITIONING","link":6},{"name":"latent_image","type":"LATENT","link":2}],"widgets_values":[42,"randomize",12,6.5,"dpmpp_2m","karras",1]},
          {"id":4,"type":"CheckpointLoaderSimple","widgets_values":["castle.safetensors"]},
          {"id":5,"type":"EmptyLatentImage","widgets_values":[512,512,1]},
          {"id":6,"type":"CLIPTextEncode","inputs":[{"name":"clip","type":"CLIP","link":3}],"widgets_values":["a castle at night"]},
          {"id":7,"type":"CLIPTextEncode","inputs":[{"name":"clip","type":"CLIP","link":5}],"widgets_values":["people"]}],
         "links":[[1,4,0,3,0,"MODEL"],[2,5,0,3,3,"LATENT"],[3,4,1,6,0,"CLIP"],[4,6,0,3,1,"CONDITIONING"],[5,4,1,7,0,"CLIP"],[6,7,0,3,2,"CONDITIONING"]]}
        """;

    [Theory]
    [InlineData("tEXt", false)]
    [InlineData("zTXt", false)]
    [InlineData("iTXt", false)]
    [InlineData("iTXt", true)]
    public void WebUiPng_ShowsWhatWasTyped(string chunk, bool afterThePixels)
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(temp.Path, afterThePixels, TextChunk(chunk, "parameters", WebUiText));

        AssertFacts(
            ImageMetadataService.Read(path),
            ("Prompt", "a red fox in the snow, (detailed fur:1.2)\nsoft morning light"),
            ("Negative prompt", "blurry, low quality\nwatermark"),
            ("Model", "fox, v2"),
            ("Seed", "1234567890"),
            ("Steps", "28"),
            ("Sampler", "DPM++ 2M Karras"));
    }

    [Fact]
    public void WebUiPng_ReadsOtherLanguages()
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(temp.Path, false, TextChunk("iTXt", "parameters", "雪の中の狐, café\nSteps: 5, Sampler: Euler a, Seed: 7, Model hash: abc123"));

        AssertFacts(
            ImageMetadataService.Read(path),
            ("Prompt", "雪の中の狐, café"),
            ("Model", "abc123"),
            ("Seed", "7"),
            ("Steps", "5"),
            ("Sampler", "Euler a"));
    }

    [Theory]
    [InlineData("photo.jpg", true)]
    [InlineData("photo.jpg", false)]
    [InlineData("photo.webp", true)]
    public void WebUiPhoto_KeepsItInTheUserComment(string name, bool bigEndian)
    {
        using var temp = TestDirectory.Create();
        var path = WriteWithComment(Path.Combine(temp.Path, name), UnicodeComment(WebUiText, bigEndian));

        var facts = ImageMetadataService.Read(path).GenerationRows;

        Assert.Equal(["Prompt", "Negative prompt", "Model", "Seed", "Steps", "Sampler"], facts.Select(fact => fact.Label));
        Assert.Equal("a red fox in the snow, (detailed fur:1.2)\nsoft morning light", facts[0].Value);
        Assert.Equal("1234567890", facts[3].Value);
    }

    [Fact]
    public void OrdinaryUserComment_IsNotGenerationData()
    {
        using var temp = TestDirectory.Create();
        var path = WriteWithComment(Path.Combine(temp.Path, "photo.jpg"), [.. "ASCII\0\0\0"u8, .. "Our holiday, day 3: the beach, lunch: pasta, weather: sunny"u8]);

        Assert.Empty(ImageMetadataService.Read(path).GenerationRows);
    }

    [Fact]
    public void ComfyUiPng_FollowsTheGraph()
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(temp.Path, false, TextChunk("tEXt", "prompt", ComfyPrompt), TextChunk("tEXt", "workflow", ComfyWorkflow));

        AssertFacts(
            ImageMetadataService.Read(path),
            ("Prompt", "a castle on a hill"),
            ("Negative prompt", "text, NaN, watermark"),
            ("Model", "castle.safetensors"),
            ("Seed", "156680208700286"),
            ("Steps", "20"),
            ("Sampler", "euler"));
    }

    [Fact]
    public void ComfyUiPng_WithOnlyTheWorkflow_StillShowsIt()
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(temp.Path, false, TextChunk("tEXt", "workflow", ComfyWorkflow));

        AssertFacts(
            ImageMetadataService.Read(path),
            ("Prompt", "a castle at night"),
            ("Negative prompt", "people"),
            ("Model", "castle.safetensors"),
            ("Seed", "42"),
            ("Steps", "12"),
            ("Sampler", "dpmpp_2m"));
    }

    [Fact]
    public void ComfyUiPng_WithSeparateSamplerNodes_FindsEachPart()
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(temp.Path, false, TextChunk("tEXt", "prompt",
            """
            {"13":{"class_type":"SamplerCustomAdvanced","inputs":{"noise":["25",0],"guider":["22",0],"sampler":["16",0],"sigmas":["17",0],"latent_image":["27",0]}},
             "6":{"class_type":"CLIPTextEncodeFlux","inputs":{"clip_l":"a lighthouse","t5xxl":"a lighthouse in a storm","clip":["11",0]}},
             "8":{"class_type":"ConditioningZeroOut","inputs":{"conditioning":["6",0]}},
             "12":{"class_type":"UNETLoader","inputs":{"unet_name":"flux.safetensors"}},
             "16":{"class_type":"KSamplerSelect","inputs":{"sampler_name":"heun"}},
             "17":{"class_type":"BasicScheduler","inputs":{"scheduler":"simple","steps":["30",0],"model":["12",0]}},
             "22":{"class_type":"CFGGuider","inputs":{"model":["12",0],"positive":["6",0],"negative":["8",0]}},
             "25":{"class_type":"RandomNoise","inputs":{"noise_seed":99}},
             "27":{"class_type":"EmptySD3LatentImage","inputs":{"width":64}},
             "30":{"class_type":"PrimitiveInt","inputs":{"value":8}}}
            """));

        AssertFacts(
            ImageMetadataService.Read(path),
            ("Prompt", "a lighthouse\na lighthouse in a storm"),
            ("Model", "flux.safetensors"),
            ("Seed", "99"),
            ("Steps", "8"),
            ("Sampler", "heun"));
    }

    [Fact]
    public void ComfyUiPng_WithASecondPass_ShowsTheFirst()
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(temp.Path, false, TextChunk("tEXt", "prompt",
            """
            {"2":{"class_type":"KSampler","inputs":{"seed":1,"steps":4,"sampler_name":"refine","positive":["6",0],"latent_image":["8",0]}},
             "6":{"class_type":"CLIPTextEncode","inputs":{"text":"a valley"}},
             "8":{"class_type":"LatentUpscale","inputs":{"samples":["9",0]}},
             "9":{"class_type":"KSampler","inputs":{"seed":2,"steps":30,"sampler_name":"draw","positive":["6",0],"latent_image":["10",0]}}}
            """));

        AssertFacts(ImageMetadataService.Read(path), ("Prompt", "a valley"), ("Seed", "2"), ("Steps", "30"), ("Sampler", "draw"));
    }

    [Fact]
    public void ComfyUiAnimation_IsNotShownAsACamera()
    {
        using var temp = TestDirectory.Create();
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Make, "workflow:" + ComfyWorkflow);
        exif.SetValue(ExifTag.Model, "prompt:" + ComfyPrompt);
        var still = Path.Combine(temp.Path, "still.webp");
        using (var image = new MagickImage(MagickColors.Teal, 8, 8))
        {
            image.SetProfile(exif);
            image.Write(still, MagickFormat.WebP);
        }

        var moving = Path.Combine(temp.Path, "moving.webp");
        using (var frames = new MagickImageCollection { new MagickImage(MagickColors.Teal, 8, 8), new MagickImage(MagickColors.Red, 8, 8) })
        {
            foreach (var frame in frames)
                frame.AnimationDelay = 10;
            frames[0].SetProfile(exif);
            frames.Write(moving, MagickFormat.WebP);
        }

        foreach (var path in new[] { still, moving })
        {
            var metadata = ImageMetadataService.Read(path);
            Assert.Equal("a castle on a hill", metadata.GenerationRows[0].Value);
            Assert.DoesNotContain(metadata.Rows, row => row.Label == Strings.MetadataCamera);
        }
    }

    [Theory]
    [InlineData("photo.jpg")]
    [InlineData("photo.png")]
    [InlineData("photo.webp")]
    public void IptcFields_AreShownAsDeclared(string name)
    {
        using var temp = TestDirectory.Create();
        var path = name.EndsWith(".png", StringComparison.Ordinal)
            ? WritePng(temp.Path, false, TextChunk("iTXt", "XML:com.adobe.xmp", Encoding.UTF8.GetString(IptcXmp)))
            : WriteWithComment(Path.Combine(temp.Path, name), [.. "ASCII\0\0\0"u8, .. "at sea"u8], IptcXmp);

        var metadata = ImageMetadataService.Read(path);

        AssertFacts(metadata, ("AI system used", "Example Painter 3.1"), ("AI prompt information", "a harbour at dusk"), ("AI prompt writer", "Ada Example"));
        Assert.Equal("Trained algorithmic media", Assert.Single(metadata.Rows, row => row.Label == "Digital source type").Value);
    }

    [Fact]
    public void LongText_IsCutWithANotice()
    {
        using var temp = TestDirectory.Create();
        var prompt = "x" + string.Concat(Enumerable.Repeat("狐", 100_000));
        var path = WritePng(temp.Path, false, TextChunk("iTXt", "parameters", $"{prompt}\nNegative prompt: rain\nSteps: 5, Sampler: Euler a, Seed: 7"));

        var facts = ImageMetadataService.Read(path).GenerationRows;

        Assert.True(facts[0].IsTruncated);
        Assert.InRange(Encoding.UTF8.GetByteCount(facts[0].Value), 256 * 1024 - 3, 256 * 1024);
        Assert.StartsWith(facts[0].Value, prompt, StringComparison.Ordinal);
        Assert.Contains("256 KB", facts[0].Notice, StringComparison.Ordinal);
        Assert.True(facts[0].Preview.Length <= 1001);
        Assert.False(facts[1].IsTruncated);
        Assert.Equal("", facts[1].Notice);
        Assert.Equal("7", facts.Single(fact => fact.Label == "Seed").Value);
    }

    [Fact]
    public void UnknownGenerator_ShowsTheRawText()
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(temp.Path, false, TextChunk("tEXt", "prompt", """{"1":{"class_type":"SomethingNew","inputs":{"idea":"a boat"}}}"""));

        AssertFacts(ImageMetadataService.Read(path), ("Other generation data", """{"1":{"class_type":"SomethingNew","inputs":{"idea":"a boat"}}}"""));
    }

    [Fact]
    public void DamagedOrHostileData_NeverHidesTheOtherMetadata()
    {
        using var temp = TestDirectory.Create();
        var loop = """{"1":{"class_type":"KSampler","inputs":{"positive":["2",0],"negative":["2",0],"seed":["2",0],"latent_image":["1",0]}},"2":{"class_type":"Loop","inputs":{"conditioning":["2",0],"back":["1",0]}}}""";
        var chain = new StringBuilder("""{"0":{"class_type":"KSampler","inputs":{"positive":["1",0],"latent_image":["1",0]}}""");
        for (var i = 1; i < 60_000; i++)
            chain.Append($",\"{i}\":{{\"class_type\":\"Step\",\"inputs\":{{\"conditioning\":[\"{i + 1}\",0]}}}}");
        chain.Append('}');
        byte[][] chunks =
        [
            TextChunk("tEXt", "prompt", loop),
            TextChunk("tEXt", "prompt", chain.ToString()),
            TextChunk("tEXt", "prompt", "{\"1\":"),
            TextChunk("tEXt", "prompt", """{"1":{"class_type":"KSampler","inputs":{"seed":"\ud800","positive":["1",0],"latent_image":["1",0]}}}"""),
            TextChunk("tEXt", "prompt", new string('[', 200_000)),
            TextChunk("tEXt", "prompt", string.Concat(Enumerable.Repeat("\"\\", 200_000))),
            TextChunk("tEXt", "workflow", "{\"nodes\":[1,null,{\"id\":{}}],\"links\":[[],5,[1]]}"),
            TextChunk("tEXt", "parameters", ""),
            Chunk("zTXt", [.. "parameters\0\0"u8, 1, 2, 3, 4]),
            Chunk("iTXt", [.. "parameters\0"u8]),
        ];

        foreach (var chunk in chunks)
        {
            var path = WritePng(temp.Path, false, chunk, TextChunk("iTXt", "XML:com.adobe.xmp", Encoding.UTF8.GetString(IptcXmp)));
            var metadata = ImageMetadataService.Read(path);
            Assert.Contains(metadata.Rows, row => row.Label == "Digital source type");
        }
    }

    [Theory]
    [InlineData("tEXt")]
    [InlineData("zTXt")]
    [InlineData("iTXt")]
    public void RemovingAllMetadata_RemovesEveryGenerationChunk(string chunk)
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(
            temp.Path,
            false,
            TextChunk(chunk, "parameters", WebUiText),
            TextChunk(chunk, "prompt", ComfyPrompt),
            TextChunk(chunk, "workflow", ComfyWorkflow),
            TextChunk(chunk, "XML:com.adobe.xmp", Encoding.UTF8.GetString(IptcXmp)));
        Assert.NotEmpty(ImageMetadataService.Read(path).GenerationRows);

        var result = MetadataEditService.StripMetadata(path, MetadataStripCategory.All);

        Assert.Contains("Text:parameters", result.RemovedTagNames);
        Assert.Contains("Text:prompt", result.RemovedTagNames);
        Assert.Contains("Text:workflow", result.RemovedTagNames);
        Assert.Equal(PhotoMetadata.Empty, ImageMetadataService.Read(path));
        Assert.DoesNotContain(ChunkTypes(File.ReadAllBytes(path)), type => type is "tEXt" or "zTXt" or "iTXt" or "eXIf");
    }

    [Theory]
    [InlineData("photo.jpg")]
    [InlineData("photo.webp")]
    public void RemovingAllMetadata_RemovesTheCommentAndTheIptcFields(string name)
    {
        using var temp = TestDirectory.Create();
        var path = WriteWithComment(Path.Combine(temp.Path, name), UnicodeComment(WebUiText, bigEndian: true), IptcXmp);
        Assert.Equal(9, ImageMetadataService.Read(path).GenerationRows.Count);

        MetadataEditService.StripMetadata(path, MetadataStripCategory.All);

        Assert.Equal(PhotoMetadata.Empty, ImageMetadataService.Read(path));
        var bytes = File.ReadAllBytes(path);
        Assert.True(bytes.AsSpan().IndexOf(Encoding.BigEndianUnicode.GetBytes("red fox")) < 0);
        Assert.True(bytes.AsSpan().IndexOf("AISystemUsed"u8) < 0);
    }

    private static byte[] IptcXmp =>
        """
        <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"><rdf:Description rdf:about="" xmlns:Iptc4xmpExt="http://iptc.org/std/Iptc4xmpExt/2008-02-29/" Iptc4xmpExt:AISystemUsed="Example Painter" Iptc4xmpExt:AISystemVersionUsed="3.1" Iptc4xmpExt:AIPromptWriterName="Ada Example"><Iptc4xmpExt:AIPromptInformation>a harbour at dusk</Iptc4xmpExt:AIPromptInformation><Iptc4xmpExt:DigitalSourceType>http://cv.iptc.org/newscodes/digitalsourcetype/trainedAlgorithmicMedia</Iptc4xmpExt:DigitalSourceType></rdf:Description></rdf:RDF></x:xmpmeta>
        """u8.ToArray();

    private static void AssertFacts(PhotoMetadata metadata, params (string Label, string Value)[] expected)
        => Assert.Equal(expected, metadata.GenerationRows.Select(fact => (fact.Label, fact.Value)));

    private static string WriteWithComment(string path, byte[] comment, byte[]? xmp = null)
    {
        using var image = new MagickImage(MagickColors.Teal, 16, 16);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.UserComment, comment);
        image.SetProfile(exif);
        if (xmp is not null)
            image.SetProfile(new ImageProfile("xmp", xmp));
        image.Write(path);
        return path;
    }

    private static byte[] UnicodeComment(string text, bool bigEndian)
        => [.. "UNICODE\0"u8, .. (bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode).GetBytes(text)];

    private static string WritePng(string folder, bool afterThePixels, params byte[][] chunks)
    {
        using var image = new MagickImage(MagickColors.Teal, 6, 4);
        image.Settings.SetDefine(MagickFormat.Png, "exclude-chunks", "all");
        var png = image.ToByteArray(MagickFormat.Png);
        var split = afterThePixels ? png.Length - 12 : 33;
        var path = Path.Combine(folder, "picture.png");
        File.WriteAllBytes(path, [.. png[..split], .. chunks.SelectMany(chunk => chunk), .. png[split..]]);
        return path;
    }

    private static byte[] TextChunk(string type, string keyword, string text) => Chunk(type, type switch
    {
        "tEXt" => [.. Encoding.ASCII.GetBytes(keyword), 0, .. Encoding.Latin1.GetBytes(text)],
        "zTXt" => [.. Encoding.ASCII.GetBytes(keyword), 0, 0, .. Pack(Encoding.Latin1.GetBytes(text))],
        _ => [.. Encoding.ASCII.GetBytes(keyword), 0, 0, 0, 0, 0, .. Encoding.UTF8.GetBytes(text)]
    });

    private static byte[] Pack(byte[] bytes)
    {
        using var packed = new MemoryStream();
        using (var stream = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            stream.Write(bytes);
        return packed.ToArray();
    }

    private static byte[] Chunk(string type, byte[] data)
    {
        byte[] content = [.. Encoding.ASCII.GetBytes(type), .. data];
        var chunk = new byte[content.Length + 8];
        BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
        content.CopyTo(chunk, 4);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(chunk.Length - 4), Crc32Checksum.Compute(content));
        return chunk;
    }

    private static List<string> ChunkTypes(byte[] png)
    {
        var types = new List<string>();
        for (var at = 8; at + 8 <= png.Length; at += 12 + BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at)))
            types.Add(Encoding.ASCII.GetString(png, at + 4, 4));
        return types;
    }
}
