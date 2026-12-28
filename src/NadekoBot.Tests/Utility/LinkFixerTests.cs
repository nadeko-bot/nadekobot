using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using Discord;
using Discord.Net;
using Discord.WebSocket;
using Microsoft.Extensions.Time.Testing;
using NadekoBot.Common;
using NadekoBot.Modules.Utility.LinkFixer;
using NadekoBot.Services;
using NadekoBot.Tests.Waifu;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NUnit.Framework;

namespace NadekoBot.Tests.Utility;

public class LinkFixerTests
{
    private const ulong GUILD = 10;

    [Test]
    public async Task Links_AreFixedInOneShortReply_AndTheSettingHidesTheOriginalEmbedsAfterIt()
    {
        var fixes = new Dictionary<string, string>(StringComparer.InvariantCultureIgnoreCase)
        {
            ["x.com"] = "fxtwitter.com"
        };

        // a link which would make the reply longer than a discord message is left out
        var content = $"https://x.com/{new string('a', DiscordConfig.MaxMessageSize)} "
                      + "see https://x.com/1 https://other.com/2\nhttps://www.X.COM/3";
        for (var i = 4; i < 4 + LinkFixerService.MAX_FIXED_LINKS; i++)
            content += $" https://x.com/{i}";

        var lines = LinkFixerService.BuildReply(content, fixes)!.Split('\n');

        Assert.That(lines, Has.Length.EqualTo(LinkFixerService.MAX_FIXED_LINKS));
        Assert.That(lines[0], Is.EqualTo("https://fxtwitter.com/1"));
        Assert.That(lines[1], Is.EqualTo("https://fxtwitter.com/3"));

        Assert.That(LinkFixerService.BuildReply("no fix for https://other.com/a", fixes), Is.Null);
        Assert.That(LinkFixerService.BuildReply(null, fixes), Is.Null);

        await AssertHidesEmbedsAsync();
    }

    private static async Task AssertHidesEmbedsAsync()
    {
        using var db = new TestDbService();
        var creds = Substitute.For<IBotCreds>();
        creds.TotalShards.Returns(1);
        var time = new FakeTimeProvider();
        LinkFixerService Create()
            => new(db, new ShardData(Substitute.For<DiscordSocketClient>(), creds), time);

        var svc = Create();
        Assert.That(await FixAsync(svc, Message()), Is.Null, "off by default");

        Assert.That(await svc.ToggleHideEmbedsAsync(GUILD), Is.True);
        Assert.That(await FixAsync(svc, Message(MessageFlags.HasThread)),
            Is.EqualTo(MessageFlags.HasThread | MessageFlags.SuppressEmbeds));
        Assert.That(await FixAsync(svc, Message(MessageFlags.SuppressEmbeds)), Is.Null, "already hidden");
        Assert.That(await FixAsync(svc, Message(), canManage: false), Is.Null, "no permission");

        var unanswered = Message();
        unanswered.Channel.SendMessageAsync().ReturnsForAnyArgs(Task.FromException<IUserMessage>(new TimeoutException()));
        Assert.ThrowsAsync<TimeoutException>(() => svc.SendFixAsync(GUILD, unanswered, "fixed", true));
        await unanswered.DidNotReceiveWithAnyArgs().ModifyAsync(default!, default);

        // only a 403 stops the next calls
        foreach (var (code, next) in new[]
                 {
                     (HttpStatusCode.NotFound, MessageFlags.SuppressEmbeds),
                     (HttpStatusCode.Forbidden, (MessageFlags?)null)
                 })
        {
            var refused = Message();
            refused.ModifyAsync(default!, default).ThrowsAsyncForAnyArgs(new HttpException(code, null));
            await svc.SendFixAsync(GUILD, refused, "fixed", true);
            Assert.That(await FixAsync(svc, Message()), Is.EqualTo(next), $"after {code}");
        }

        time.Advance(TimeSpan.FromMinutes(6));
        Assert.That(await FixAsync(svc, Message()), Is.EqualTo(MessageFlags.SuppressEmbeds));

        var restarted = Create();
        await restarted.OnReadyAsync();
        Assert.That(restarted.AreEmbedsHidden(GUILD), Is.True);
        Assert.That(await restarted.ToggleHideEmbedsAsync(GUILD), Is.False);
        Assert.That(await FixAsync(restarted, Message()), Is.Null, "turned off");

        restarted = Create();
        await restarted.OnReadyAsync();
        Assert.That(restarted.AreEmbedsHidden(GUILD), Is.False);
    }

    private static IUserMessage Message(MessageFlags? flags = null)
    {
        var msg = Substitute.For<IUserMessage>();
        var channel = Substitute.For<IMessageChannel>();
        msg.Channel.Returns(channel);
        msg.Flags.Returns(flags);
        return msg;
    }

    // the flags which the bot set, or null when it did not edit the message
    private static async Task<MessageFlags?> FixAsync(LinkFixerService svc, IUserMessage msg, bool canManage = true)
    {
        MessageFlags? set = null;
        msg.WhenForAnyArgs(x => x.ModifyAsync(default!, default))
           .Do(call =>
           {
               var props = new MessageProperties();
               call.Arg<Action<MessageProperties>>()(props);
               set = props.Flags.Value;
           });

        await svc.SendFixAsync(GUILD, msg, "fixed", canManage);
        await msg.Channel.ReceivedWithAnyArgs(1).SendMessageAsync();
        return set;
    }
}
