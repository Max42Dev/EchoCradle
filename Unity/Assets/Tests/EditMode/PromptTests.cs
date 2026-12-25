using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Prompts;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

public sealed class PromptTests
{
    private static PromptLibrary Library() => new PromptLibrary(Path.Combine(Application.dataPath, "Data", "Prompts"));

    private static string Words(int count) => string.Join(" ", Enumerable.Range(1, count).Select(i => "word" + i));

    private static TextShortener Answering(List<JArray> calls, params string[] answers)
    {
        int next = 0;
        return new TextShortener(Library(), (messages, schema, maxTokens, token) =>
        {
            calls.Add(messages);
            string answer = answers[next++];
            if (answer == null) throw new InvalidOperationException("model failed");
            return Task.FromResult(new JObject { ["summary"] = answer });
        });
    }

    [Test]
    public void Template_FillsMessagesAndDropsLinesWithoutValues()
    {
        var template = new PromptTemplate("t",
            "# system\r\nYou are {self.name}.\r\nEarlier: {self.summary}\r\nReturn {\"ok\": true}.\r\n\r\n# user\r\n{input}\r\n");
        JArray messages = template.Render(new PromptValues()
            .Set("self.name", "Mira").Set("self.summary", "").Set("input", "Tell me {story.hidden}"));
        Assert.That(messages.Count, Is.EqualTo(2));
        Assert.That((string)messages[0]["role"], Is.EqualTo("system"));
        Assert.That((string)messages[0]["content"], Is.EqualTo("You are Mira.\nReturn {\"ok\": true}."));
        Assert.That((string)messages[1]["content"], Is.EqualTo("Tell me {story.hidden}"), "Values are never templates.");
    }

    [Test]
    public void Template_RejectsUnknownNamesAndMissingSections()
    {
        var template = new PromptTemplate("t", "# user\n{player.nmae}");
        Assert.Throws<KeyNotFoundException>(() => template.Render(new PromptValues().Set("player.name", "Max")));
        Assert.Throws<InvalidDataException>(() => new PromptTemplate("t", "no section"));
        Assert.Throws<ArgumentException>(() => Library().Load("../Interview"));
    }

    [Test]
    public async Task Shorten_ShortTextNeedsNoModel()
    {
        var calls = new List<JArray>();
        Assert.That(await Answering(calls).ShortenAsync(" " + Words(20) + " ", 20), Is.EqualTo((Words(20), true)));
        Assert.That(await Answering(calls).ShortenAsync(null, 20), Is.EqualTo(("", true)));
        Assert.That(calls, Is.Empty);
    }

    [Test]
    public async Task Shorten_SendsPromptAndShortensALongAnswerAgain()
    {
        var calls = new List<JArray>();
        var result = await Answering(calls, Words(60), Words(18)).ShortenAsync(Words(200), 20);
        Assert.That(result, Is.EqualTo((Words(18), true)));
        Assert.That((string)calls[0][0]["content"], Does.Contain("about 20 words"));
        Assert.That((string)calls[0][1]["content"], Is.EqualTo(Words(200)));
        Assert.That((string)calls[1][1]["content"], Is.EqualTo(Words(60)));
    }

    [Test]
    public async Task Shorten_RetriesAndKeepsASlightlyLongSummary()
    {
        Assert.That(await Answering(new List<JArray>(), null, Words(20)).ShortenAsync(Words(200), 20),
            Is.EqualTo((Words(20), true)));
        Assert.That(await Answering(new List<JArray>(), Words(35), null).ShortenAsync(Words(200), 20),
            Is.EqualTo((Words(35), true)));
    }

    [Test]
    public async Task Shorten_WithoutUsableModelCutsAtASentenceAndSaysSo()
    {
        string text = "Max paid the debt. Mira was glad about it. " + Words(50);
        Assert.That(await new TextShortener(Library(), (TextShortener.ModelCall)null).ShortenAsync(text, 10),
            Is.EqualTo(("Max paid the debt. Mira was glad about it.", false)));
        Assert.That(await Answering(new List<JArray>(), "", Words(80)).ShortenAsync(text, 10),
            Is.EqualTo(("Max paid the debt. Mira was glad about it.", false)));
        Assert.That(await Answering(new List<JArray>(), null, null).ShortenAsync(Words(50), 5),
            Is.EqualTo((Words(5) + "...", false)));
    }

    [Test]
    public void Shorten_CancellationIsNotAFallback()
    {
        using (var stop = new CancellationTokenSource())
        {
            stop.Cancel();
            Assert.That(async () => await Answering(new List<JArray>(), "x").ShortenAsync(Words(50), 5, stop.Token),
                Throws.InstanceOf<OperationCanceledException>());
        }
    }
}
