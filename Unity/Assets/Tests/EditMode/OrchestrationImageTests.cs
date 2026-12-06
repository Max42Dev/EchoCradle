using System;
using System.Reflection;
using EchoCradle.Orchestration;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

public sealed class OrchestrationImageTests
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    /// <summary>SOI, one baseline frame header (width x height, 3 components), EOI.</summary>
    private static byte[] Jpeg(int width = 32, int height = 16, bool end = true)
    {
        var bytes = new System.Collections.Generic.List<byte>
        {
            0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x11, 0x08, (byte)(height >> 8), (byte)height,
            (byte)(width >> 8), (byte)width, 0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01
        };
        if (end) bytes.AddRange(new byte[] { 0xFF, 0xD9 });
        return bytes.ToArray();
    }

    private static object Internal(string type, string name, params object[] args)
    {
        Type owner = typeof(OrchestratorClient).Assembly.GetType("EchoCradle.Orchestration." + type);
        try { return owner.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, args); }
        catch (TargetInvocationException error) { throw error.InnerException; }
    }

    private static void Validate(JArray messages) => Internal("OrchestratorImages", "ValidateMessages", messages);

    private static JObject User(params JToken[] parts) =>
        new JObject { ["role"] = "user", ["content"] = new JArray(parts) };

    private static JObject Text(string text) => new JObject { ["type"] = "text", ["text"] = text };

    private static string Code(TestDelegate action) => Assert.Throws<OrchestratorException>(action).Code;

    [Test]
    public void MediaType_PngAndJpeg_AreRecognisedByContent()
    {
        Assert.That(OrchestratorImages.MediaType(Png), Is.EqualTo("image/png"));
        Assert.That(OrchestratorImages.MediaType(Jpeg()), Is.EqualTo("image/jpeg"));
    }

    [Test]
    public void MediaType_WebpBrokenOrOversizedImages_AreRejected()
    {
        byte[] webp = System.Text.Encoding.ASCII.GetBytes("RIFF\x10\0\0\0WEBPVP8 \x04\0\0\0abcd");
        Assert.That(Code(() => OrchestratorImages.MediaType(webp)), Is.EqualTo("INVALID_IMAGE"));
        Assert.That(Code(() => OrchestratorImages.MediaType(Jpeg(end: false))), Is.EqualTo("INVALID_IMAGE"));
        Assert.That(Code(() => OrchestratorImages.MediaType(Jpeg(width: 8193))), Is.EqualTo("INVALID_IMAGE"));
        Assert.That(Code(() => OrchestratorImages.MediaType(Jpeg(width: 8192, height: 4097))),
            Is.EqualTo("INVALID_IMAGE"));
        byte[] truncated = new byte[Png.Length - 4];
        Array.Copy(Png, truncated, truncated.Length);
        Assert.That(Code(() => OrchestratorImages.MediaType(truncated)), Is.EqualTo("INVALID_IMAGE"));
        Assert.That(Code(() => OrchestratorImages.MediaType(new byte[0])), Is.EqualTo("INVALID_IMAGE"));
    }

    [Test]
    public void Messages_TextAndTheThreeImageForms_AreAccepted()
    {
        string id = Guid.NewGuid().ToString("D");
        Validate(new JArray(
            new JObject { ["role"] = "system", ["content"] = "Describe images." },
            User(Text("What is this?"), OrchestratorImages.Part(Png),
                new JObject { ["type"] = "image", ["artifact_id"] = id },
                new JObject { ["type"] = "image", ["job"] = Guid.NewGuid().ToString("D") }),
            new JObject { ["role"] = "assistant", ["content"] = new JArray(Text("A square.")) }));
    }

    [Test]
    public void Messages_MisplacedOrMalformedImages_AreRejected()
    {
        JObject image = new JObject { ["type"] = "image", ["artifact_id"] = Guid.NewGuid().ToString("D") };
        JArray[] invalid =
        {
            new JArray(new JObject { ["role"] = "system", ["content"] = new JArray(image.DeepClone()) }),
            new JArray(new JObject { ["role"] = "assistant", ["content"] = new JArray(image.DeepClone()) }),
            new JArray(User(new JObject { ["type"] = "image_url", ["image_url"] = "http://x/a.png" })),
            new JArray(User(new JObject { ["type"] = "image", ["url"] = "http://x/a.png" })),
            new JArray(User(new JObject { ["type"] = "image", ["artifact_id"] = "not-a-uuid" })),
            new JArray(User(new JObject { ["type"] = "image", ["data"] = "iVBORw0KGgo=" })),
            new JArray(User(new JObject { ["type"] = "image", ["artifact_id"] = Guid.NewGuid().ToString("D"),
                ["job"] = Guid.NewGuid().ToString("D") })),
            new JArray(User(new JObject { ["type"] = "text", ["text"] = "hi", ["extra"] = 1 })),
            new JArray(User()),
            new JArray(new JObject { ["role"] = "user", ["content"] = 5 }),
        };
        foreach (JArray messages in invalid)
            Assert.That(Code(() => Validate(messages)), Is.EqualTo("INVALID_TEXT"), messages.ToString());
    }

    [Test]
    public void Messages_ImageAndPartLimits_AreEnforced()
    {
        var nine = new JArray();
        for (int i = 0; i < OrchestratorImages.ImagesLimit + 1; i++)
            nine.Add(User(new JObject { ["type"] = "image", ["artifact_id"] = Guid.NewGuid().ToString("D") }));
        Assert.That(Code(() => Validate(nine)), Is.EqualTo("INVALID_TEXT"));
        var parts = new JArray();
        for (int i = 0; i < 33; i++) parts.Add(Text("x"));
        Assert.That(Code(() => Validate(new JArray(new JObject { ["role"] = "user", ["content"] = parts }))),
            Is.EqualTo("INVALID_TEXT"));
        Assert.That(Code(() => Validate(new JArray(User(OrchestratorImages.Part(Jpeg(end: false)))))),
            Is.EqualTo("INVALID_IMAGE"));
    }

    [Test]
    public void Capabilities_VisionFlag_IsReadStrictly()
    {
        JObject Caps(JToken vision) => new JObject { ["kinds"] = new JObject { ["text"] = new JObject { ["vision"] = vision } } };
        Assert.That(OrchestratorImages.AgenticSeesImages(Caps(true)), Is.True);
        Assert.That(OrchestratorImages.AgenticSeesImages(Caps(false)), Is.False);
        Assert.That(OrchestratorImages.AgenticSeesImages(Caps("true")), Is.False);
        Assert.That(OrchestratorImages.AgenticSeesImages(new JObject { ["kinds"] = new JObject() }), Is.False);
        Assert.That(OrchestratorImages.AgenticSeesImages(null), Is.False);
    }

    [Test]
    public void Reasoning_NullUsesTheModelDefaultAndOffIsSent()
    {
        JObject Spec(OrchestratorReasoning? reasoning)
        {
            var spec = new JObject();
            Internal("OrchestratorTextOptions", "Apply", spec, null, reasoning, null, null);
            return spec;
        }
        Assert.That(Spec(null).ContainsKey("reasoning"), Is.False);
        Assert.That((string)Spec(OrchestratorReasoning.Off)["reasoning"], Is.EqualTo("off"));
        Assert.That((string)Spec(OrchestratorReasoning.High)["reasoning"], Is.EqualTo("high"));
    }
}
