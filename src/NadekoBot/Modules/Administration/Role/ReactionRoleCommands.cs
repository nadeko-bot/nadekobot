using NadekoBot.Db.Models;
using NadekoBot.Modules.Administration.Services;

namespace NadekoBot.Modules.Administration;

public partial class Administration
{
    public partial class ReactionRoleCommands : NadekoModule
    {
        private readonly IReactionRoleService _rero;

        public ReactionRoleCommands(IReactionRoleService rero)
        {
            _rero = rero;
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageRoles)]
        [BotPerm(GuildPerm.ManageRoles)]
        public async Task ReRoAdd(
            ulong messageId,
            string emoteStr,
            IRole role,
            int group = 0,
            int levelReq = 0)
        {
            if (group < 0)
                return;

            if (levelReq < 0)
                return;

            if (ctx.User.Id != ctx.Guild.OwnerId
                && ((IGuildUser)ctx.User).GetRoles().Max(x => x.Position) <= role.Position)
            {
                await Response().Error(strs.hierarchy).SendAsync();
                return;
            }

            if (!BotCanReactHere())
            {
                await Response().Error(strs.insuf_perms_i).SendAsync();
                return;
            }

            // the save below is the real guard; this read only saves the reaction calls at the limit
            if (!await _rero.CanAddReactionRoleAsync(ctx.Guild.Id, messageId, emoteStr))
            {
                await Response()
                      .Error(strs.rero_server_max(ReactionRolesService.MAX_REACTION_ROLES_PER_SERVER))
                      .SendAsync();
                return;
            }

            var msg = await ctx.Channel.GetMessageAsync(messageId);
            if (msg is null)
            {
                await Response().Error(strs.rero_message_not_found).SendAsync();
                return;
            }

            // the reaction comes before the save, because Discord checks the emote only when the bot adds it
            var emote = emoteStr.ToIEmote();
            try
            {
                await msg.AddReactionAsync(emote);
            }
            catch (Exception ex) when (ex is HttpException or TimeoutException)
            {
                Log.Information(ex, "Unable to add the reaction of a reaction role in {GuildId}", ctx.Guild.Id);
                await Response().Error(strs.rero_reaction_failed).SendAsync();
                return;
            }

            var res = await _rero.AddReactionRole(ctx.Guild,
                msg,
                emoteStr,
                role,
                group,
                levelReq);

            if (res.IsT0)
            {
                await ctx.OkAsync();
                return;
            }

            try
            {
                await msg.RemoveReactionAsync(emote, ctx.Client.CurrentUser);
            }
            catch (Exception ex) when (ex is HttpException or TimeoutException)
            {
                Log.Information(ex, "Unable to remove the reaction of a refused reaction role in {GuildId}", ctx.Guild.Id);
            }

            await Response()
                  .Error(strs.rero_server_max(ReactionRolesService.MAX_REACTION_ROLES_PER_SERVER))
                  .SendAsync();
        }

        // a 403 counts toward the ip block, so the bot checks its cached permissions before the message calls
        private bool BotCanReactHere(bool addReactions = true)
        {
            var bot = ((SocketGuild)ctx.Guild).CurrentUser;
            var perms = ctx.Channel switch
            {
                // a thread has no overwrites of its own, so its permissions come from the parent
                SocketThreadChannel { ParentChannel: { } parent } => bot.GetPermissions(parent),
                SocketThreadChannel => ChannelPermissions.None,
                IGuildChannel channel => bot.GetPermissions(channel),
                _ => ChannelPermissions.None
            };

            return perms is { ViewChannel: true, ReadMessageHistory: true }
                   && (perms.AddReactions || !addReactions);
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageRoles)]
        [BotPerm(GuildPerm.ManageRoles)]
        public async Task ReRoList(int page = 1)
        {
            if (--page < 0)
                return;

            var allReros = await _rero.GetReactionRolesAsync(ctx.Guild.Id);

            await Response()
                  .Paginated()
                  .Items(allReros.OrderBy(x => x.Group).ToList())
                  .PageSize(10)
                  .CurrentPage(page)
                  .Page((items, _) =>
                  {
                      var embed = CreateEmbed()
                          .WithOkColor();

                      var content = string.Empty;
                      foreach (var g in items
                                        .GroupBy(x => x.MessageId)
                                        .OrderBy(x => x.Key))
                      {
                          var messageId = g.Key;
                          content +=
                              $"[{messageId}](https://discord.com/channels/{ctx.Guild.Id}/{g.First().ChannelId}/{g.Key})\n";

                          var groupGroups = g.GroupBy(x => x.Group);

                          foreach (var ggs in groupGroups)
                          {
                              content += $"`< {(ggs.Key == 0 ? ("Not Exclusive (Group 0)") : ($"Group {ggs.Key}"))} >`\n";

                              foreach (var rero in ggs)
                              {
                                  content +=
                                      $"\t{rero.Emote} -> {(ctx.Guild.GetRole(rero.RoleId)?.Mention ?? "<missing role>")}";
                                  if (rero.LevelReq > 0)
                                      content += $" (lvl {rero.LevelReq}+)";
                                  content += '\n';
                              }
                          }
                      }

                      embed.WithDescription(string.IsNullOrWhiteSpace(content)
                          ? "There are no reaction roles on this server"
                          : content);

                      return embed;
                  })
                  .SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageRoles)]
        [BotPerm(GuildPerm.ManageRoles)]
        public async Task ReRoRemove(ulong messageId, IRole? role = null)
        {
            if (role is null)
            {
                var succ = await _rero.RemoveReactionRoles(ctx.Guild.Id, messageId);
                if (succ)
                    await ctx.OkAsync();
                else
                    await ctx.ErrorAsync();
                return;
            }

            var entries = await _rero.GetReactionRolesForRoleAsync(ctx.Guild.Id, messageId, role.Id);
            if (entries.Count == 0)
            {
                await Response().Error(strs.rero_not_found).SendAsync();
                return;
            }

            if (entries.Count == 1)
            {
                await ReRoRemoveEntryInternalAsync(messageId, entries.First());
                return;
            }

            var items = entries.ToArray();
            if (!HasButtons)
            {
                if (await PickEntryInternalAsync(strs.rero_select_to_delete, items) is { } picked)
                    await ReRoRemoveEntryInternalAsync(messageId, picked);
                return;
            }

            await Response()
                  .Paginated()
                  .Items(items)
                  .PageSize(1)
                  .Page((pageItems, _) =>
                  {
                      var entry = pageItems.FirstOrDefault();
                      if (entry is null)
                          return CreateEmbed().WithErrorColor().WithDescription(GetText(strs.rero_not_found));

                      return CreateEmbed()
                          .WithOkColor()
                          .WithTitle(GetText(strs.rero_select_to_delete))
                          .AddField("Emote", entry.Emote, true)
                          .AddField("Role", ctx.Guild.GetRole(entry.RoleId)?.Mention ?? entry.RoleId.ToString(), true)
                          .AddField("Group", entry.Group.ToString(), true)
                          .AddField("Level Req", entry.LevelReq.ToString(), true);
                  })
                  .Interaction(currentPage =>
                  {
                      var entry = items.Skip(currentPage).FirstOrDefault();
                      if (entry is null)
                          return Task.FromResult<NadekoInteractionBase?>(null);

                      var inter = _inter.Create(ctx.User.Id,
                          new ButtonBuilder()
                              .WithStyle(ButtonStyle.Danger)
                              .WithEmote(new Emoji("\U0001f5d1\ufe0f"))
                              .WithCustomId("rero:delete"),
                          async (smc) =>
                          {
                              await smc.DeferAsync();
                              var oldEmote = await _rero.RemoveReactionRoleAsync(
                                  ctx.Guild.Id,
                                  messageId,
                                  entry.Emote);

                              if (oldEmote is not null)
                                  await RemoveBotReactionAsync(messageId, oldEmote);

                              await smc.Message.ModifyAsync(mp =>
                              {
                                  mp.Embed = CreateEmbed()
                                      .WithOkColor()
                                      .WithTitle(GetText(strs.rero_deleted))
                                      .AddField("Emote", entry.Emote, true)
                                      .AddField("Role",
                                          ctx.Guild.GetRole(entry.RoleId)?.Mention ?? entry.RoleId.ToString(), true)
                                      .Build();
                                  mp.Components = new ComponentBuilder().Build();
                              });
                          },
                          clearAfter: false);

                      return Task.FromResult<NadekoInteractionBase?>(inter);
                  })
                  .SendAsync();
        }

        private async Task<ReactionRoleV2?> PickEntryInternalAsync(LocStr title, ReactionRoleV2[] entries)
            => await PickTypedAsync(GetText(title),
                entries,
                x => $"{x.Emote} {ctx.Guild.GetRole(x.RoleId)?.Mention ?? x.RoleId.ToString()} | Group {x.Group} | Level Req {x.LevelReq}");

        private async Task ReRoRemoveEntryInternalAsync(ulong messageId, ReactionRoleV2 entry)
        {
            var oldEmote = await _rero.RemoveReactionRoleAsync(ctx.Guild.Id, messageId, entry.Emote);

            if (oldEmote is null)
            {
                await ctx.ErrorAsync();
                return;
            }

            await RemoveBotReactionAsync(messageId, oldEmote);
            await ctx.OkAsync();
        }

        // the reaction role is already gone, so a failure only leaves the bot's reaction on the message
        private async Task RemoveBotReactionAsync(ulong messageId, string emote)
        {
            if (!BotCanReactHere(addReactions: false))
                return;

            try
            {
                var msg = await ctx.Channel.GetMessageAsync(messageId);
                if (msg is not null)
                    await msg.RemoveReactionAsync(emote.ToIEmote(), ctx.Client.CurrentUser);
            }
            catch (Exception ex) when (ex is HttpException or TimeoutException)
            {
                Log.Information(ex, "Unable to remove the reaction of a removed reaction role in {GuildId}", ctx.Guild.Id);
            }
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageRoles)]
        [BotPerm(GuildPerm.ManageRoles)]
        public async Task ReRoDeleteAll()
        {
            await _rero.RemoveAllReactionRoles(ctx.Guild.Id);
            await ctx.OkAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageRoles)]
        [BotPerm(GuildPerm.ManageRoles)]
        [Ratelimit(60)]
        public async Task ReRoTransfer(ulong fromMessageId, ulong toMessageId)
        {
            // checked before the move, because the moved rows stay moved when the reactions fail
            if (!BotCanReactHere())
            {
                await Response().Error(strs.insuf_perms_i).SendAsync();
                return;
            }

            var msg = await ctx.Channel.GetMessageAsync(toMessageId);
            if (msg is null)
            {
                await Response().Error(strs.rero_message_not_found).SendAsync();
                return;
            }

            var reactions = await _rero.TransferReactionRolesAsync(ctx.Guild.Id,
                fromMessageId,
                toChannelId: ctx.Channel.Id,
                toMessageId: toMessageId);

            if (reactions.Count == 0)
            {
                await ctx.ErrorAsync();
                return;
            }

            var added = 0;
            foreach (var r in reactions)
            {
                try
                {
                    await msg.AddReactionAsync(r);
                    added++;
                }
                catch (Exception ex) when (ex is HttpException or TimeoutException)
                {
                    Log.Information(ex,
                        "Reaction role transfer added {Added} of {Total} reactions in {GuildId}",
                        added,
                        reactions.Count,
                        ctx.Guild.Id);
                    break;
                }
            }

            if (added == reactions.Count)
            {
                await ctx.OkAsync();
                return;
            }

            await Response()
                  .Error(strs.rero_transfer_reactions_failed(string.Join(' ', reactions.Skip(added))))
                  .SendAsync();
        }

        [Cmd]
        [RequireContext(ContextType.Guild)]
        [UserPerm(GuildPerm.ManageRoles)]
        [BotPerm(GuildPerm.ManageRoles)]
        public async Task ReRoEmote(ulong messageId, string newEmoteStr, IRole role)
        {
            if (ctx.User.Id != ctx.Guild.OwnerId
                && ((IGuildUser)ctx.User).GetRoles().Max(x => x.Position) <= role.Position)
            {
                await Response().Error(strs.hierarchy).SendAsync();
                return;
            }

            if (!BotCanReactHere())
            {
                await Response().Error(strs.insuf_perms_i).SendAsync();
                return;
            }

            var msg = await ctx.Channel.GetMessageAsync(messageId);
            if (msg is null)
            {
                await Response().Error(strs.rero_message_not_found).SendAsync();
                return;
            }

            var newEmote = newEmoteStr.ToIEmote();

            var entries = await _rero.GetReactionRolesForRoleAsync(ctx.Guild.Id, messageId, role.Id);
            if (entries.Count == 0)
            {
                await Response().Error(strs.rero_not_found).SendAsync();
                return;
            }

            if (entries.Count == 1)
            {
                await ChangeEmoteInternalAsync(entries.First());
                return;
            }

            var items = entries.ToArray();
            if (!HasButtons)
            {
                if (await PickEntryInternalAsync(strs.rero_select_to_edit, items) is { } picked)
                    await ChangeEmoteInternalAsync(picked);
                return;
            }

            async Task ChangeEmoteInternalAsync(ReactionRoleV2 entry)
            {
                if (await ReRoEmoteInternalAsync(msg, entry, newEmoteStr, newEmote) is { } err)
                    await Response().Error(err).SendAsync();
                else
                    await ctx.OkAsync();
            }

            await Response()
                  .Paginated()
                  .Items(items)
                  .PageSize(1)
                  .Page((pageItems, _) =>
                  {
                      var entry = pageItems.FirstOrDefault();
                      if (entry is null)
                          return CreateEmbed().WithErrorColor().WithDescription(GetText(strs.rero_not_found));

                      return CreateEmbed()
                          .WithOkColor()
                          .WithTitle(GetText(strs.rero_select_to_edit))
                          .AddField("Emote", entry.Emote, true)
                          .AddField("Role", ctx.Guild.GetRole(entry.RoleId)?.Mention ?? entry.RoleId.ToString(), true)
                          .AddField("Group", entry.Group.ToString(), true)
                          .AddField("Level Req", entry.LevelReq.ToString(), true);
                  })
                  .Interaction(currentPage =>
                  {
                      var entry = items.Skip(currentPage).FirstOrDefault();
                      if (entry is null)
                          return Task.FromResult<NadekoInteractionBase?>(null);

                      var inter = _inter.Create(ctx.User.Id,
                          new ButtonBuilder()
                              .WithStyle(ButtonStyle.Primary)
                              .WithEmote(new Emoji("\u2705"))
                              .WithCustomId("rero:emote"),
                          async (smc) =>
                          {
                              await smc.DeferAsync();
                              var error = await ReRoEmoteInternalAsync(msg, entry, newEmoteStr, newEmote);

                              await smc.Message.ModifyAsync(mp =>
                              {
                                  mp.Embed = error is { } err
                                      ? CreateEmbed()
                                        .WithErrorColor()
                                        .WithDescription(GetText(err))
                                        .Build()
                                      : CreateEmbed()
                                        .WithOkColor()
                                        .WithTitle(GetText(strs.rero_emote_changed))
                                        .AddField("Old Emote", entry.Emote, true)
                                        .AddField("New Emote", newEmoteStr, true)
                                        .AddField("Role",
                                            ctx.Guild.GetRole(entry.RoleId)?.Mention ?? entry.RoleId.ToString(), true)
                                        .Build();
                                  mp.Components = new ComponentBuilder().Build();
                              });
                          },
                          clearAfter: false);

                      return Task.FromResult<NadekoInteractionBase?>(inter);
                  })
                  .SendAsync();
        }

        // null when the emote changed, else the error for the admin
        private async Task<LocStr?> ReRoEmoteInternalAsync(
            IMessage msg,
            ReactionRoleV2 entry,
            string newEmoteStr,
            IEmote newEmote)
        {
            // the button can come minutes after the command
            if (!BotCanReactHere())
                return strs.insuf_perms_i;

            // the reaction comes before the save, because Discord checks the emote only when the bot adds it
            try
            {
                await msg.AddReactionAsync(newEmote);
            }
            catch (Exception ex) when (ex is HttpException or TimeoutException)
            {
                Log.Information(ex, "Unable to add the new reaction of a reaction role in {GuildId}", ctx.Guild.Id);
                return strs.rero_reaction_failed;
            }

            var change = await _rero.ChangeReactionRoleEmoteAsync(
                ctx.Guild.Id,
                msg.Id,
                entry.Emote,
                newEmoteStr);

            if (change == ReactionRoleEmoteChange.NotFound)
                return strs.rero_not_found;

            // the new reaction stays, because it belongs to the reaction role which has that emote
            if (change == ReactionRoleEmoteChange.EmoteTaken)
                return strs.rero_emote_taken;

            // another text of the same emote, so a removal would take away the reaction which the bot just added
            var oldEmote = entry.Emote.ToIEmote();
            if (oldEmote.Equals(newEmote))
                return null;

            try
            {
                await msg.RemoveReactionAsync(oldEmote, ctx.Client.CurrentUser);
            }
            catch (Exception ex) when (ex is HttpException or TimeoutException)
            {
                Log.Information(ex, "Unable to remove the old reaction of a reaction role in {GuildId}", ctx.Guild.Id);
            }

            return null;
        }
    }
}