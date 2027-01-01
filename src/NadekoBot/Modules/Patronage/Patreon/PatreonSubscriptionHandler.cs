namespace NadekoBot.Modules.Patronage;

public sealed class PatreonSubscriptionHandler(
    IBotCredsProvider credsProvider,
    IHttpClientFactory httpFactory,
    TimeProvider? timeProvider = null)
    : ISubscriptionHandler, INService
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    private readonly PatreonClient _patreonClient = new(
        credsProvider.GetCreds().Patreon.ClientId,
        credsProvider.GetCreds().Patreon.ClientSecret,
        credsProvider.GetCreds().Patreon.RefreshToken,
        httpFactory);

    public async IAsyncEnumerable<IReadOnlyCollection<ISubscriberData>> GetPatronsAsync()
    {
        var botCreds = credsProvider.GetCreds();

        if (string.IsNullOrWhiteSpace(botCreds.Patreon.CampaignId)
            || string.IsNullOrWhiteSpace(botCreds.Patreon.ClientId)
            || string.IsNullOrWhiteSpace(botCreds.Patreon.ClientSecret)
            || string.IsNullOrWhiteSpace(botCreds.Patreon.RefreshToken))
            yield break;

        var result = await _patreonClient.RefreshTokenAsync(false);
        if (!result.TryPickT0(out _, out var error))
        {
            Log.Warning("Unable to refresh patreon token: {ErrorMessage}", error.Value);
            yield break;
        }

        var patreonCreds = _patreonClient.GetCredentials();

        credsProvider.ModifyCredsFile(c =>
        {
            c.Patreon.AccessToken = patreonCreds.AccessToken;
            c.Patreon.RefreshToken = patreonCreds.RefreshToken;
        });

        IAsyncEnumerable<IReadOnlyCollection<PatreonMemberData>> data;
        try
        {
            var maybeUserData = await _patreonClient.GetMembersAsync(botCreds.Patreon.CampaignId);
            data = maybeUserData.Match(
                static userData => userData,
                static err =>
                {
                    Log.Warning("Error while getting patreon members: {ErrorMessage}", err.Value);
                    return AsyncEnumerable.Empty<IReadOnlyCollection<PatreonMemberData>>();
                });
        }
        catch (Exception ex)
        {
            Log.Warning(ex,
                "Unexpected error while refreshing patreon members: {ErroMessage}",
                ex.Message);

            yield break;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        await foreach (var batch in data)
        {
            var toReturn = batch.Where(x => IsRelevant(x, now))
                                .Select(x => x.ToMonthly(now))
                                .Where(x => x.ChargeStatus == SubscriptionChargeStatus.Refunded
                                            || (x.PaidThru is null ? x.Cents > 0 : x.PaidThru > now))
                                .ToArray();

            if (toReturn.Length > 0)
                yield return toReturn;
        }
    }

    private static bool IsRelevant(PatreonMemberData member, DateTime now)
    {
        if (member.LastCharge?.ToUniversalTime() is not { } lastCharge)
            return false;

        // a refund can come long after the charge, and it takes the entitled amount away
        if (member.ChargeStatus == SubscriptionChargeStatus.Refunded)
            return lastCharge >= now.AddYears(-1);

        return member.PledgeCadence > 1
               || lastCharge.ToDateOnly() >= new DateOnly(now.Year, now.Month, 1);
    }
}
