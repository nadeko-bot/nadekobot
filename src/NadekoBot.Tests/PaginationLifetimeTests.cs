using System;
using NadekoBot.Extensions;
using NUnit.Framework;

namespace NadekoBot.Tests;

[TestFixture]
public sealed class PaginationLifetimeTests
{
    private static TimeSpan Min(double minutes)
        => TimeSpan.FromMinutes(minutes);

    [Test]
    public void TimeLeft_TenMinutesAfterTheLastClickAndAtMostOneHour()
    {
        Assert.That(PaginationLifetime.TimeLeft(Min(0), Min(0)), Is.EqualTo(Min(10)));
        Assert.That(PaginationLifetime.TimeLeft(Min(9), Min(9)), Is.EqualTo(Min(1)));
        Assert.That(PaginationLifetime.TimeLeft(Min(10), Min(10)), Is.EqualTo(TimeSpan.Zero));
        Assert.That(PaginationLifetime.TimeLeft(Min(30), Min(2)), Is.EqualTo(Min(8)));
        Assert.That(PaginationLifetime.TimeLeft(Min(55), Min(1)), Is.EqualTo(Min(5)));
        Assert.That(PaginationLifetime.TimeLeft(Min(61), Min(0)), Is.EqualTo(TimeSpan.Zero));
    }
}
