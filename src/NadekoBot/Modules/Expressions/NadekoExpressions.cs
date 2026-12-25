#nullable disable

using System.Text;
using NadekoBot.Db.Models;

namespace NadekoBot.Modules.NadekoExpressions;

[Name("Expressions")]
public sealed class NadekoExpressions(IBotCreds creds, IHttpClientFactory clientFactory)
    : NadekoModule<NadekoExpressionsService>
{
    private bool AdminInGuildOrOwnerInDm()
        => (ctx.Guild is null && BotPolicy.IsRealOwner(creds, ctx.Message))
           || (ctx.Guild is not null && ((IGuildUser)ctx.User).GuildPermissions.Administrator);

    private async Task ExprAddInternalAsync(string key, string message)
    {
        if (string.IsNullOrWhiteSpace(message) || string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        var ex = await _service.AddAsync(ctx.Guild?.Id, key, message);

        await Response()
            .Embed(CreateEmbed()
                .WithOkColor()
                .WithTitle(GetText(strs.expr_new))
                .WithDescription($"#{new kwum(ex.Id)}")
                .AddField(GetText(strs.trigger), key)
                .AddField(GetText(strs.response),
                    message.Length > 1024 ? GetText(strs.redacted_too_long) : message))
            .SendAsync();
    }

    [Cmd]
    [UserPerm(GuildPerm.Administrator)]
    public async Task ExprToggleGlobal()
    {
        var result = await _service.ToggleGlobalExpressionsAsync(ctx.Guild.Id);
        if (result)
            await Response().Confirm(strs.expr_global_disabled).SendAsync();
        else
            await Response().Confirm(strs.expr_global_enabled).SendAsync();
    }

    [Cmd]
    [UserPerm(GuildPerm.Administrator)]
    [RequireContext(ContextType.Guild)]
    public async Task ExprOverride()
    {
        var currentlyEnabled = _service.IsExpressionOverrideEnabled(ctx.Guild.Id);
        var confirmStr = currentlyEnabled
            ? strs.expr_override_disable_confirm
            : strs.expr_override_enable_confirm;

        var embed = CreateEmbed()
            .WithPendingColor()
            .WithDescription(GetText(confirmStr));

        if (!await PromptUserConfirmAsync(embed))
            return;

        var newState = !currentlyEnabled;
        await _service.SetExpressionOverrideAsync(ctx.Guild.Id, newState);

        if (newState)
            await Response().Confirm(strs.expr_override_enabled).SendAsync();
        else
            await Response().Confirm(strs.expr_override_disabled).SendAsync();
    }

    [Cmd]
    [UserPerm(GuildPerm.Administrator)]
    public async Task ExprAddServer(string trigger, [Leftover] string response)
    {
        if (string.IsNullOrWhiteSpace(response) || string.IsNullOrWhiteSpace(trigger))
        {
            return;
        }

        await ExprAddInternalAsync(trigger, response);
    }


    [Cmd]
    public async Task ExprAdd(string trigger, [Leftover] string response)
    {
        if (string.IsNullOrWhiteSpace(response) || string.IsNullOrWhiteSpace(trigger))
        {
            return;
        }

        if (!AdminInGuildOrOwnerInDm())
        {
            await Response().Error(strs.expr_insuff_perms).SendAsync();
            return;
        }

        await ExprAddInternalAsync(trigger, response);
    }

    [Cmd]
    public async Task ExprEdit(string input, [Leftover] string message)
    {
        if (string.IsNullOrWhiteSpace(message) || string.IsNullOrWhiteSpace(input))
            return;

        if (!IsValidExprEditor())
        {
            await Response().Error(strs.expr_insuff_perms).SendAsync();
            return;
        }

        var allExprs = _service.GetExpressionsFor(ctx.Guild?.Id);

        var triggerMatches = allExprs
            .Where(x => x.Trigger.Equals(input, StringComparison.OrdinalIgnoreCase));

        var idMatch = kwum.TryParse(input, out var id)
            ? _service.GetExpression(ctx.Guild?.Id, id)
            : null;

        var matches = triggerMatches
            .Concat(idMatch is not null ? [idMatch] : [])
            .DistinctBy(x => x.Id)
            .ToArray();

        if (matches.Length == 0)
        {
            await Response().Error(strs.expr_no_found).SendAsync();
            return;
        }

        if (matches.Length > 1 && !HasButtons)
        {
            var picked = await PickExprInternalAsync(strs.expr_edit_select, matches);
            if (picked is null)
                return;

            matches = [picked];
        }

        if (matches.Length == 1)
        {
            var ex = await _service.EditAsync(ctx.Guild?.Id, matches[0].Id, message);
            if (ex is not null)
            {
                await Response()
                    .Embed(CreateEmbed()
                        .WithOkColor()
                        .WithTitle(GetText(strs.expr_edited))
                        .WithDescription($"#{(kwum)ex.Id}")
                        .AddField(GetText(strs.trigger), ex.Trigger)
                        .AddField(GetText(strs.response),
                            message.Length > 1024 ? GetText(strs.redacted_too_long) : message))
                    .SendAsync();
            }
            else
            {
                await Response().Error(strs.expr_no_found).SendAsync();
            }

            return;
        }

        await Response()
            .Paginated()
            .Items(matches)
            .PageSize(1)
            .Page((items, _) =>
            {
                var expr = items.FirstOrDefault();
                if (expr is null)
                    return CreateEmbed().WithErrorColor().WithDescription(GetText(strs.expr_no_found));

                return CreateEmbed()
                    .WithOkColor()
                    .WithTitle(GetText(strs.expr_edit_select))
                    .WithDescription($"#{(kwum)expr.Id}")
                    .AddField(GetText(strs.trigger), expr.Trigger.TrimTo(1024))
                    .AddField(GetText(strs.response), expr.Response.TrimTo(1024));
            })
            .Interaction(currentPage =>
            {
                var expr = matches.Skip(currentPage).FirstOrDefault();
                if (expr is null)
                    return Task.FromResult<NadekoInteractionBase>(null);

                var inter = _inter.Create(ctx.User.Id,
                    new ButtonBuilder()
                        .WithStyle(ButtonStyle.Primary)
                        .WithEmote(new Emoji("📝"))
                        .WithCustomId("expr:edit"),
                    async (smc) =>
                    {
                        await _service.EditAsync(ctx.Guild?.Id, expr.Id, message);
                        await smc.Message.ModifyAsync(mp =>
                        {
                            mp.Embed = CreateEmbed()
                                .WithOkColor()
                                .WithTitle(GetText(strs.expr_edited))
                                .WithDescription($"#{(kwum)expr.Id}")
                                .AddField(GetText(strs.trigger), expr.Trigger.TrimTo(1024))
                                .AddField(GetText(strs.response),
                                    message.Length > 1024
                                        ? GetText(strs.redacted_too_long)
                                        : message.TrimTo(1024))
                                .Build();
                            mp.Components = new ComponentBuilder().Build();
                        });
                    },
                    clearAfter: false);

                return Task.FromResult(inter);
            })
            .SendAsync();
    }

    private bool IsValidExprEditor()
        => (ctx.Guild is not null && ((IGuildUser)ctx.User).GuildPermissions.Administrator)
           || (ctx.Guild is null && BotPolicy.IsRealOwner(creds, ctx.Message));

    [Cmd]
    [Priority(1)]
    public async Task ExprList(int page = 1)
    {
        if (--page < 0 || page > 999)
        {
            return;
        }

        var allExpressions = _service.GetExpressionsFor(ctx.Guild?.Id)
            .OrderBy(x => x.Trigger)
            .ToArray();

        if (!allExpressions.Any())
        {
            await Response().Error(strs.expr_no_found).SendAsync();
            return;
        }

        await Response()
            .Paginated()
            .Items(allExpressions)
            .PageSize(20)
            .CurrentPage(page)
            .Page((exprs, _) =>
            {
                var desc = exprs
                    .Select(ex => $"{(ex.ContainsAnywhere ? "🗯" : "◾")}"
                                  + $"{(ex.DmResponse ? "✉" : "◾")}"
                                  + $"{(ex.AutoDeleteTrigger ? "❌" : "◾")}"
                                  + $"`{(kwum)ex.Id}` {ex.Trigger}"
                                  + (string.IsNullOrWhiteSpace(ex.Reactions)
                                      ? string.Empty
                                      : " // " + string.Join(" ", ex.GetReactions())))
                    .Join('\n');

                return CreateEmbed().WithOkColor().WithTitle(GetText(strs.expressions)).WithDescription(desc);
            })
            .SendAsync();
    }

    [Cmd]
    public async Task ExprPrint(kwum id)
    {
        var found = _service.GetExpression(ctx.Guild?.Id, id);

        if (found is null)
        {
            await Response().Error(strs.expr_no_found_id).SendAsync();
            return;
        }

        var inter = CreateEditInteraction(id, found);

        await Response()
            .Interaction(IsValidExprEditor() ? inter : null)
            .Embed(CreateEmbed()
                .WithOkColor()
                .WithDescription($"#{id}")
                .AddField(GetText(strs.trigger), found.Trigger.TrimTo(1024))
                .AddField(GetText(strs.response),
                    found.Response.TrimTo(1000).Replace("](", "]\\(")))
            .SendAsync();
    }

    [Cmd]
    public async Task ExprSearch([Leftover] string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return;

        var allExpressions = _service.GetExpressionsFor(ctx.Guild?.Id)
            .Where(x => x.Trigger.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || x.Response.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Trigger)
            .ToArray();

        if (allExpressions.Length == 0)
        {
            await Response().Error(strs.expr_no_found).SendAsync();
            return;
        }

        await Response()
            .Paginated()
            .Items(allExpressions)
            .PageSize(20)
            .Page((exprs, _) =>
            {
                var desc = exprs
                    .Select(ex => $"{(ex.ContainsAnywhere ? "🗯" : "◾")}"
                                  + $"{(ex.DmResponse ? "✉" : "◾")}"
                                  + $"{(ex.AutoDeleteTrigger ? "❌" : "◾")}"
                                  + $"`{(kwum)ex.Id}` {ex.Trigger}"
                                  + (string.IsNullOrWhiteSpace(ex.Reactions)
                                      ? string.Empty
                                      : " // " + string.Join(" ", ex.GetReactions())))
                    .Join('\n');

                return CreateEmbed()
                    .WithOkColor()
                    .WithTitle(GetText(strs.expr_search_results(query)))
                    .WithDescription(desc);
            })
            .SendAsync();
    }

    private NadekoInteractionBase CreateEditInteraction(kwum id, NadekoExpression found)
    {
        var modal = new ModalBuilder()
            .WithCustomId("expr:edit_modal")
            .WithTitle($"Edit expression {id}")
            .AddTextInput(GetText(strs.response),
                "expr:edit_modal:response",
                TextInputStyle.Paragraph,
                minLength: 1,
                value: found.Response);

        var inter = _inter.Create(ctx.User.Id,
            new ButtonBuilder()
                .WithEmote(Emoji.Parse("📝"))
                .WithLabel("Edit")
                .WithStyle(ButtonStyle.Primary)
                .WithCustomId("test"),
            modal,
            async (sm) =>
            {
                var msg = sm.Data.Components.FirstOrDefault()?.Value;

                await ExprEdit(id.ToString(), msg);
            }
        );
        return inter;
    }

    public async Task ExprDeleteInternalAsync(kwum id)
    {
        var ex = await _service.DeleteAsync(ctx.Guild?.Id, id);

        if (ex is not null)
        {
            await Response()
                .Embed(CreateEmbed()
                    .WithOkColor()
                    .WithTitle(GetText(strs.expr_deleted))
                    .WithDescription($"#{id}")
                    .AddField(GetText(strs.trigger), ex.Trigger.TrimTo(1024))
                    .AddField(GetText(strs.response), ex.Response.TrimTo(1024)))
                .SendAsync();
        }
        else
        {
            await Response().Error(strs.expr_no_found_id).SendAsync();
        }
    }

    [Cmd]
    [UserPerm(GuildPerm.Administrator)]
    [RequireContext(ContextType.Guild)]
    public async Task ExprDeleteServer([Leftover] string input)
        => await ExprDeleteByInputInternalAsync(input);

    [Cmd]
    public async Task ExprDelete([Leftover] string input)
    {
        if (!AdminInGuildOrOwnerInDm())
        {
            await Response().Error(strs.expr_insuff_perms).SendAsync();
            return;
        }

        await ExprDeleteByInputInternalAsync(input);
    }

    private Task<NadekoExpression> PickExprInternalAsync(LocStr title, NadekoExpression[] matches)
        => PickTypedAsync(GetText(title),
            matches,
            x => $"`#{(kwum)x.Id}` {x.Trigger.TrimTo(40)}: {x.Response.TrimTo(80)}");

    private async Task ExprDeleteByInputInternalAsync(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return;

        var allExprs = _service.GetExpressionsFor(ctx.Guild?.Id);

        var triggerMatches = allExprs
            .Where(x => x.Trigger.Equals(input, StringComparison.OrdinalIgnoreCase));

        var idMatch = kwum.TryParse(input, out var id)
            ? _service.GetExpression(ctx.Guild?.Id, id)
            : null;

        var matches = triggerMatches
            .Concat(idMatch is not null ? [idMatch] : [])
            .DistinctBy(x => x.Id)
            .ToArray();

        if (matches.Length == 0)
        {
            await Response().Error(strs.expr_no_found).SendAsync();
            return;
        }

        if (matches.Length > 1 && !HasButtons)
        {
            var picked = await PickExprInternalAsync(strs.expr_delete_select, matches);
            if (picked is null)
                return;

            matches = [picked];
        }

        if (matches.Length == 1)
        {
            await ExprDeleteInternalAsync((kwum)matches[0].Id);
            return;
        }

        await Response()
            .Paginated()
            .Items(matches)
            .PageSize(1)
            .Page((items, _) =>
            {
                var expr = items.FirstOrDefault();
                if (expr is null)
                    return CreateEmbed().WithErrorColor().WithDescription(GetText(strs.expr_no_found));

                return CreateEmbed()
                    .WithOkColor()
                    .WithTitle(GetText(strs.expr_delete_select))
                    .WithDescription($"#{(kwum)expr.Id}")
                    .AddField(GetText(strs.trigger), expr.Trigger.TrimTo(1024))
                    .AddField(GetText(strs.response), expr.Response.TrimTo(1024));
            })
            .Interaction(currentPage =>
            {
                var expr = matches.Skip(currentPage).FirstOrDefault();
                if (expr is null)
                    return Task.FromResult<NadekoInteractionBase>(null);

                var inter = _inter.Create(ctx.User.Id,
                    new ButtonBuilder()
                        .WithStyle(ButtonStyle.Danger)
                        .WithEmote(new Emoji("🗑️"))
                        .WithCustomId("expr:delete"),
                    async (smc) =>
                    {
                        await _service.DeleteAsync(ctx.Guild?.Id, expr.Id);
                        await smc.Message.ModifyAsync(mp =>
                        {
                            mp.Embed = CreateEmbed()
                                .WithOkColor()
                                .WithTitle(GetText(strs.expr_deleted))
                                .WithDescription($"#{(kwum)expr.Id}")
                                .AddField(GetText(strs.trigger), expr.Trigger.TrimTo(1024))
                                .AddField(GetText(strs.response), expr.Response.TrimTo(1024))
                                .Build();
                            mp.Components = new ComponentBuilder().Build();
                        });
                    },
                    clearAfter: false);

                return Task.FromResult(inter);
            })
            .SendAsync();
    }

    [Cmd]
    public async Task ExprReact(kwum id, params string[] emojiStrs)
    {
        if (!AdminInGuildOrOwnerInDm())
        {
            await Response().Error(strs.expr_insuff_perms).SendAsync();
            return;
        }

        var ex = _service.GetExpression(ctx.Guild?.Id, id);
        if (ex is null)
        {
            await Response().Error(strs.expr_no_found_id).SendAsync();
            return;
        }

        if (emojiStrs.Length == 0)
        {
            await _service.ResetExprReactions(ctx.Guild?.Id, id);
            await Response().Confirm(strs.expr_reset(Format.Bold(id.ToString()))).SendAsync();
            return;
        }

        var succ = new List<string>();
        foreach (var emojiStr in emojiStrs)
        {
            var emote = emojiStr.ToIEmote();

            // i should try adding these emojis right away to the message, to make sure the bot can react with these emojis. If it fails, skip that emoji
            try
            {
                await ctx.Message.AddReactionAsync(emote);
                await Task.Delay(100);
                succ.Add(emojiStr);

                if (succ.Count >= 3)
                {
                    break;
                }
            }
            catch
            {
            }
        }

        if (succ.Count == 0)
        {
            await Response().Error(strs.invalid_emojis).SendAsync();
            return;
        }

        await _service.SetExprReactions(ctx.Guild?.Id, id, succ);


        await Response()
            .Confirm(strs.expr_set(Format.Bold(id.ToString()),
                succ.Select(static x => x.ToString()).Join(", ")))
            .SendAsync();
    }

    [Cmd]
    public Task ExprCa(kwum id)
        => InternalExprEdit(id, ExprField.ContainsAnywhere);

    [Cmd]
    public Task ExprDm(kwum id)
        => InternalExprEdit(id, ExprField.DmResponse);

    [Cmd]
    public Task ExprAd(kwum id)
        => InternalExprEdit(id, ExprField.AutoDelete);

    [Cmd]
    public Task ExprAt(kwum id)
        => InternalExprEdit(id, ExprField.AllowTarget);

    [Cmd]
    [OwnerOnly]
    public async Task ExprsReload()
    {
        await _service.TriggerReloadExpressions();

        await ctx.OkAsync();
    }

    private async Task InternalExprEdit(kwum id, ExprField option)
    {
        if (!AdminInGuildOrOwnerInDm())
        {
            await Response().Error(strs.expr_insuff_perms).SendAsync();
            return;
        }

        var (success, newVal) = await _service.ToggleExprOptionAsync(ctx.Guild?.Id, id, option);
        if (!success)
        {
            await Response().Error(strs.expr_no_found_id).SendAsync();
            return;
        }

        if (newVal)
        {
            await Response()
                .Confirm(strs.option_enabled(Format.Code(option.ToString()),
                    Format.Code(id.ToString())))
                .SendAsync();
        }
        else
        {
            await Response()
                .Confirm(strs.option_disabled(Format.Code(option.ToString()),
                    Format.Code(id.ToString())))
                .SendAsync();
        }
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [UserPerm(GuildPerm.Administrator)]
    public async Task ExprClear()
    {
        if (await PromptUserConfirmAsync(CreateEmbed()
                .WithTitle("Expression clear")
                .WithDescription("This will delete all expressions on this server.")))
        {
            var count = _service.DeleteAllExpressions(ctx.Guild.Id);
            await Response().Confirm(strs.exprs_cleared(count)).SendAsync();
        }
    }

    [Cmd]
    public async Task ExprsExport()
    {
        if (!AdminInGuildOrOwnerInDm())
        {
            await Response().Error(strs.expr_insuff_perms).SendAsync();
            return;
        }

        _ = ctx.Channel.TriggerTypingAsync();

        var serialized = _service.ExportExpressions(ctx.Guild?.Id);
        await using var stream = await FluxerLinks.WriteFile(serialized, ctx.Channel.Id).ToStream();
        await ctx.User.SendFileAsync(stream,
            $"exprs-export_{DateTime.UtcNow:yyyy-MM-dd-HH-mm-ss}_{(ctx.Guild is { } guild ? FluxerIdMap.WithoutPrefix(guild.Id).ToString() : "global")}.yml");
    }

    [Cmd]
    [Ratelimit(300)]
    public async Task ExprsImport([Leftover] string input = null)
    {
        if (!AdminInGuildOrOwnerInDm())
        {
            await Response().Error(strs.expr_insuff_perms).SendAsync();
            return;
        }

        input = input?.Trim();

        _ = ctx.Channel.TriggerTypingAsync();

        if (input is null)
        {
            var attachment = ctx.Message.Attachments.FirstOrDefault();
            if (attachment is null)
            {
                await Response().Error(strs.expr_import_no_input).SendAsync();
                return;
            }

            if (attachment.Size > NadekoExpressionsService.MAX_IMPORT_CHARS)
            {
                await Response().Error(strs.expr_import_invalid_data).SendAsync();
                return;
            }

            using var client = clientFactory.CreateClient();
            var bytes = await client.GetBytesLimitedAsync(attachment.Url, NadekoExpressionsService.MAX_IMPORT_CHARS);
            input = bytes is null ? null : FluxerLinks.ReadFile(Encoding.UTF8.GetString(bytes), ctx.Channel.Id);

            if (string.IsNullOrWhiteSpace(input))
            {
                await Response().Error(strs.expr_import_no_input).SendAsync();
                return;
            }
        }

        var succ = await _service.ImportExpressionsAsync(ctx.Guild?.Id, input);
        if (!succ)
        {
            await Response().Error(strs.expr_import_invalid_data).SendAsync();
            return;
        }

        await ctx.OkAsync();
    }
}