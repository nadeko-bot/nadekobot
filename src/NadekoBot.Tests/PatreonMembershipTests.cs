#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Discord.WebSocket;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Nadeko.Common;
using NadekoBot.Common;
using NadekoBot.Common.Configs;
using NadekoBot.Db.Models;
using NadekoBot.Extensions;
using NadekoBot.Modules.Gambling.Services;
using NadekoBot.Modules.Patronage;
using NadekoBot.Modules.Utility;
using NadekoBot.Services;
using NadekoBot.Services.Currency;
using NadekoBot.Tests.Waifu;
using NSubstitute;
using NUnit.Framework;

namespace NadekoBot.Tests;

public sealed class PatreonMembershipTests
{
    private sealed record Member(
        string Id,
        int Cents,
        string Charged,
        string Status = "Paid",
        object? Cadence = null,
        string? NextCharge = null,
        int TierCents = 0);

    private sealed class FakePatreon : HttpMessageHandler
    {
        public List<Member> Members { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            object body = request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
                ? new { access_token = "a", refresh_token = "r", expires_in = 100_000 }
                : new
                {
                    data = Members.Select(static m => new
                    {
                        type = "member",
                        attributes = new
                        {
                            currently_entitled_amount_cents = m.Cents,
                            last_charge_date = m.Charged,
                            last_charge_status = m.Status,
                            pledge_cadence = m.Cadence,
                            next_charge_date = m.NextCharge,
                        },
                        relationships = new
                        {
                            user = new { data = new { id = m.Id, type = "user" } },
                            currently_entitled_tiers = new
                            {
                                data = m.TierCents == 0 ? [] : new[] { new { id = m.Id, type = "tier" } }
                            }
                        }
                    }),
                    // a tier can have the same id as a user
                    included = Members.SelectMany(static m => new object[]
                    {
                        new { type = "tier", id = m.Id, attributes = new { amount_cents = m.TierCents } },
                        new
                        {
                            type = "user",
                            id = m.Id,
                            attributes = new { social_connections = new { discord = new { user_id = m.Id } } }
                        }
                    })
                };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body))
            });
        }
    }

    private static DateTime Utc(string date)
        => DateTimeOffset.Parse(date).UtcDateTime;

    private static PatreonSubscriptionHandler CreateHandler(FakePatreon patreon, TimeProvider time)
    {
        var creds = Substitute.For<IBotCredsProvider>();
        creds.GetCreds().Returns(new Creds
        {
            Patreon = new() { CampaignId = "1", ClientId = "c", ClientSecret = "s", RefreshToken = "r" }
        });

        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(patreon, false));
        return new(creds, http, time);
    }

    [Test]
    public async Task Members_AnnualOnesGetMonthlyValues_AndRefundsAreKept()
    {
        using var patreon = new FakePatreon();
        patreon.Members.AddRange(
        [
            // $10 a month with a 16% annual discount
            new("1", 10_080, "2026-10-31T10:00:00Z", Cadence: 12, NextCharge: "2027-10-31T00:00:00Z", TierCents: 1000),
            // an annual-only tier has the yearly price, and a paused campaign renews later
            new("2", 6000, "2026-12-20T10:00:00Z", Cadence: "12", NextCharge: "2028-01-20T00:00:00Z", TierCents: 6000),
            new("3", 500, "2027-02-10T10:00:00Z", Cadence: 1, TierCents: 1000),
            new("4", 500, "2027-01-31T10:00:00Z", Cadence: 1, TierCents: 500),
            new("5", 0, "2027-01-31T10:00:00Z", "Refunded", 1),
            new("6", 0, "2026-12-15T10:00:00Z", "Refunded by Patreon", 12),
            // the paid year is over
            new("7", 10_080, "2025-02-01T10:00:00Z", "Paid", 12)
        ]);

        var time = new FakeTimeProvider(new(Utc("2027-02-28T12:00:00Z")));
        var subs = new List<ISubscriberData>();
        await foreach (var batch in CreateHandler(patreon, time).GetPatronsAsync())
            subs.AddRange(batch);

        Assert.That(subs.Select(static x => (x.UserId, x.Cents, x.ChargeStatus)), Is.EqualTo(new[]
        {
            (1ul, 1000, SubscriptionChargeStatus.Paid),
            (2ul, 500, SubscriptionChargeStatus.Paid),
            (3ul, 500, SubscriptionChargeStatus.Paid),
            (5ul, 0, SubscriptionChargeStatus.Refunded),
            (6ul, 0, SubscriptionChargeStatus.Refunded),
        }));
        Assert.That(subs.Take(3).Select(static x => (x.LastCharge!.Value.ToUniversalTime(), x.PaidThru)), Is.EqualTo(new[]
        {
            (Utc("2027-02-28T10:00:00Z"), (DateTime?)Utc("2027-10-31T00:00:00Z")),
            (Utc("2027-02-20T10:00:00Z"), Utc("2028-01-20T00:00:00Z")),
            (Utc("2027-02-10T10:00:00Z"), null),
        }));
    }

    [Test]
    public async Task Patrons_AnnualYearPaysOnceAMonth_AndARefundEndsOnlyThatPatron()
    {
        using var db = new TestDbService();
        using var patreon = new FakePatreon();
        var time = new FakeTimeProvider(new(Utc("2027-01-10T12:00:00Z")));
        var handler = CreateHandler(patreon, time);
        var client = Substitute.For<DiscordSocketClient>();
        var sender = Substitute.For<IMessageSenderService>();
        var service = new PatronageService(null!, db, client, handler, null!, null!, sender, time);

        var flowers = new Dictionary<ulong, List<long>> { [1] = [], [2] = [] };
        var currency = Substitute.For<ICurrencyService>();
        currency.AddAsync(Arg.Any<ulong>(), Arg.Do<long>(static _ => { }), Arg.Any<TxData?>())
                .Returns(Task.CompletedTask)
                .AndDoes(x => flowers[x.ArgAt<ulong>(0)].Add(x.ArgAt<long>(1)));
        // the default rate is 1 flower for a cent
        var gambling = new GamblingConfigService(new YamlSeria(), Substitute.For<IPubSub>(), new BotPolicy(false));
        await new CurrencyRewardService(currency, service, db, sender, gambling, client).OnReadyAsync();

        async Task PollAsync(string? date, params Member[] members)
        {
            if (date is not null)
                time.SetUtcNow(new(Utc(date)));

            patreon.Members.Clear();
            patreon.Members.AddRange(members);

            // the second poll of the same data changes nothing
            for (var i = 0; i < 2; i++)
            {
                await foreach (var batch in handler.GetPatronsAsync())
                    await service.ProcesssPatronsAsync(batch);
            }
        }

        async Task<DateTime> ValidThruAsync(ulong userId)
        {
            await using var ctx = db.GetDbContext();
            return await ctx.GetTable<PatronUser>()
                            .Where(x => x.UserId == userId)
                            .Select(x => x.ValidThru)
                            .FirstAsyncLinqToDB();
        }

        var other = new Member("2", 500, "2027-01-05T10:00:00Z", Cadence: 1);
        await PollAsync(null, new("1", 1000, "2027-01-10T10:00:00Z", Cadence: 1), other);
        Assert.That(flowers[1], Is.EqualTo(new long[] { 1100 }));
        Assert.That(flowers[2], Is.EqualTo(new long[] { 525 }));

        await PollAsync("2027-01-12T12:00:00Z", new("1", 0, "2027-01-10T10:00:00Z", "Refunded", 1), other);
        Assert.That(await ValidThruAsync(1), Is.EqualTo(DateTime.MinValue));
        Assert.That(await ValidThruAsync(2), Is.EqualTo(Utc("2027-02-05T00:00:00Z")));

        // the refund of another patron does not change the reward for an upgrade
        await PollAsync(null, other with { Cents = 1000 });
        Assert.That(flowers[2], Is.EqualTo(new long[] { 525, 575 }));

        // paying again in the month of the refund gives the perks back, but no second reward
        await PollAsync("2027-01-15T12:00:00Z", new Member("1", 1000, "2027-01-15T10:00:00Z", Cadence: 1));
        Assert.That(await ValidThruAsync(1), Is.EqualTo(Utc("2027-02-15T00:00:00Z")));

        var renewal = other with { Cents = 1000, Charged = "2027-02-05T10:00:00Z" };
        var annual = new Member("1", 10_080, "2027-01-31T10:00:00Z", Cadence: 12, TierCents: 1000);
        for (var day = Utc("2027-01-31T12:00:00Z"); day < Utc("2028-01-31T00:00:00Z"); day = day.AddDays(5))
        {
            await PollAsync(day.ToString("O"), day < Utc(renewal.Charged) ? [annual] : [annual, renewal]);
            Assert.That(await ValidThruAsync(1), Is.EqualTo(Utc("2028-01-31T00:00:00Z")));
        }

        Assert.That(flowers[1], Is.EqualTo(Enumerable.Repeat(1100L, 12)));
        Assert.That(flowers[2], Is.EqualTo(new long[] { 525, 575, 1100 }));
        Assert.That(await ValidThruAsync(2), Is.EqualTo(Utc("2027-03-05T00:00:00Z")));

        // a late renewal gives nothing before the payment
        await PollAsync("2028-02-02T12:00:00Z", annual);
        Assert.That(flowers[1], Has.Count.EqualTo(12));

        var renewed = annual with { Charged = "2028-02-03T10:00:00Z" };
        await PollAsync("2028-02-03T12:00:00Z", renewed);
        Assert.That(flowers[1], Has.Count.EqualTo(13));
        Assert.That(await ValidThruAsync(1), Is.EqualTo(Utc("2029-02-03T00:00:00Z")));

        await PollAsync("2028-03-01T12:00:00Z", renewed with { Cents = 0, Status = "Partially Refunded", TierCents = 0 });
        Assert.That(flowers[1], Has.Count.EqualTo(13));
        Assert.That(await ValidThruAsync(1), Is.EqualTo(Utc("2028-03-01T00:00:00Z")));
    }
}
