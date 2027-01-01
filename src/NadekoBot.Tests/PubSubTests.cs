using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nadeko.Common;
using NadekoBot.Common.Fluxer;
using NUnit.Framework;

namespace NadekoBot.Tests
{
    public class PubSubTests
    {
        [Test]
        public async Task DeliversToEachSubscriptionUntilItsOwnUnsub_AndDoesNotWaitForFluxer()
        {
            TypedKey<object> key = "test_key";
            var pubsub = new EventPubSub();
            var data = new object();
            var received = new List<(string, object)>();

            ValueTask First(object d)
            {
                received.Add(("first", d));
                return default;
            }

            ValueTask Second(object d)
            {
                received.Add(("second", d));
                return default;
            }

            await pubsub.Sub(key, First);
            await pubsub.Sub(key, Second);
            await pubsub.Sub(key, Second);
            await pubsub.Unsub(key, Second);

            await pubsub.Unsub(key, _ => default);
            await pubsub.Unsub(key, d =>
            {
                received.Add(("first", d));
                return default;
            });

            await pubsub.Pub(key, data);
            Assert.That(received, Is.EquivalentTo(new[] { ("first", data), ("second", data) }));

            received.Clear();
            await pubsub.Unsub(key, First);
            await pubsub.Unsub(key, Second);
            await pubsub.Pub(key, data);
            Assert.That(received, Is.Empty);

            // A slow handler on Fluxer gets each event in order, and the publisher on Discord does not wait for it.
            TypedKey<int> slow = "slow";
            TypedKey<int> settings = "settings";
            var fluxer = new FluxerPubSub(pubsub);
            var answer = new TaskCompletionSource();
            var allDone = new TaskCompletionSource();
            var numbers = new List<int>();
            await fluxer.Sub(slow, async x =>
            {
                await answer.Task;
                numbers.Add(x);
                if (x == FluxerPubSub.MAX_WAITING + 1)
                    allDone.SetResult();
                else if (x == 0)
                    throw new InvalidOperationException("one bad event");
            });

            // One more than the queue can hold, so the oldest event which waits is gone.
            for (var i = 0; i <= FluxerPubSub.MAX_WAITING + 1; i++)
                Assert.That(pubsub.Pub(slow, i).IsCompletedSuccessfully, Is.True);

            answer.SetResult();
            await allDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(numbers, Is.EqualTo(Enumerable.Range(0, FluxerPubSub.MAX_WAITING + 2).Where(x => x != 1)));

            // A change of the settings is there when Pub returns, or the next change could overwrite it.
            var setting = 0;
            await fluxer.Sub(settings, x =>
            {
                setting = x;
                return default;
            });
            _ = fluxer.Pub(settings, 5);
            Assert.That(setting, Is.EqualTo(5));
        }
    }
}
