using System;
using System.Reflection;
using EchoCradle.Orchestration;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

/// <summary>The optional conversation ID of text calls (session-tied prompt caching, exp. 0118).</summary>
public sealed class OrchestrationConversationTests
{
    private static object Internal(string name, params object[] args)
    {
        Type owner = typeof(OrchestratorClient).Assembly.GetType("EchoCradle.Orchestration.OrchestratorTextOptions");
        try { return owner.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, args); }
        catch (TargetInvocationException error) { throw error.InnerException; }
    }

    private static JObject Spec(string conversationId)
    {
        var spec = new JObject();
        Internal("Apply", spec, null, null, null, conversationId);
        return spec;
    }

    private static bool Valid(string conversationId) =>
        (bool)Internal("Valid", 256, null, 30000, null, conversationId);

    [Test]
    public void ConversationId_IsSentOnlyWhenNamed()
    {
        Assert.That(Spec(null).ContainsKey("conversation_id"), Is.False);
        Assert.That((string)Spec("npc.ilse")["conversation_id"], Is.EqualTo("npc.ilse"));
    }

    [Test]
    public void ConversationId_MirrorsTheServiceBounds()
    {
        Assert.That(Valid(null), Is.True);
        Assert.That(Valid("npc.ilse"), Is.True);
        Assert.That(Valid("agent:god-mode_2"), Is.True);
        Assert.That(Valid(Guid.NewGuid().ToString("D")), Is.True);
        Assert.That(Valid(new string('x', 64)), Is.True);
        Assert.That(Valid(""), Is.False);
        Assert.That(Valid(new string('x', 65)), Is.False);
        Assert.That(Valid("npc ilse"), Is.False);
        Assert.That(Valid("npc/ilse"), Is.False);
        Assert.That(Valid("é"), Is.False);
    }

    [Test]
    public void ConversationKey_IsAlwaysAValidConversationId()
    {
        Assert.That(EchoCradle.Rpg.GameplayAgentService.ConversationKey("npc", "npc_ilse-2"), Is.EqualTo("npc.npc_ilse-2"));
        Assert.That(EchoCradle.Rpg.GameplayAgentService.ConversationKey("interview", null), Is.EqualTo("interview"));
        Assert.That(EchoCradle.Rpg.GameplayAgentService.ConversationKey("npc", "Ilse von Kräh/2"), Is.EqualTo("npc.Ilse_von_Kr_h_2"));
        string longKey = EchoCradle.Rpg.GameplayAgentService.ConversationKey("npc", new string('x', 100));
        Assert.That(longKey.Length, Is.EqualTo(64));
        Assert.That(Valid(longKey), Is.True);
    }
}
