namespace NadekoBot.Common;

public abstract partial class NadekoModule
{
    private const int MAX_TYPED_CHOICES = 20;
    private const int MAX_TYPED_CHOICE_CHARS = 150;

    private static readonly ConcurrentDictionary<(ulong UserId, ulong ChannelId), CancellationTokenSource> _typedPrompts = new();

    /// <summary>False on Fluxer, which has no buttons, menus and forms.</summary>
    protected bool HasButtons
        => !FluxerIdMap.IsFluxer(ctx.Client.CurrentUser.Id);

    private async Task<bool> PromptTypedConfirmInternalAsync(EmbedBuilder embed)
    {
        embed.WithFooter(GetText(strs.prompt_type_yes));
        var answer = await PromptTypedInternalAsync(embed, static x => x.ToLowerInvariant() is "yes" or "no");
        return string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Shows a numbered list, and the member types the number of one entry. Returns null without a choice.</summary>
    protected async Task<T?> PickTypedAsync<T>(string title, IReadOnlyList<T> items, Func<T, string> format)
        where T : class
    {
        var count = Math.Min(items.Count, MAX_TYPED_CHOICES);
        var lines = items.Take(count).Select((x, i) => $"`{i + 1}.` {format(x).TrimTo(MAX_TYPED_CHOICE_CHARS)}");
        if (items.Count > count)
            lines = lines.Append($"… +{items.Count - count}");

        var embed = CreateEmbed()
                    .WithPendingColor()
                    .WithTitle(title)
                    .WithDescription(string.Join('\n', lines))
                    .WithFooter(GetText(strs.prompt_type_number(count)));

        var answer = await PromptTypedInternalAsync(embed, x => int.TryParse(x, out var n) && n >= 1 && n <= count);
        return answer is null ? null : items[int.Parse(answer) - 1];
    }

    private async Task<string?> PromptTypedInternalAsync(EmbedBuilder embed, Func<string, bool> validate)
    {
        // The answer does not name its question, so only the newest question of the member stays open.
        var key = (ctx.User.Id, ctx.Channel.Id);
        var cancel = new CancellationTokenSource();
        _typedPrompts.AddOrUpdate(key,
            static (_, x) => x,
            static (_, old, x) =>
            {
                old.Cancel();
                return x;
            },
            cancel);
        try
        {
            await Response().Embed(embed).SendAsync();
            var answer = await GetUserInputAsync(ctx.User.Id,
                ctx.Channel.Id,
                x => validate(x.Trim()),
                30_000,
                cancel.Token);

            return cancel.IsCancellationRequested ? null : answer?.Trim();
        }
        finally
        {
            _typedPrompts.TryRemove(new(key, cancel));
        }
    }
}
