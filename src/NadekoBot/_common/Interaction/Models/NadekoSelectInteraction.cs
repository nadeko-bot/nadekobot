namespace NadekoBot;

public sealed class NadekoButtonSelectInteractionHandler : NadekoInteractionBase
{
    public NadekoButtonSelectInteractionHandler(
        DiscordSocketClient client,
        ulong authorId,
        SelectMenuBuilder menu,
        Func<SocketMessageComponent, Task> onAction,
        bool onlyAuthor,
        bool singleUse = true,
        bool clearAfter = true)
        : base(client, authorId, menu.CustomId, onAction, onlyAuthor, singleUse, clearAfter)
    {
        Menu = menu;
    }

    public SelectMenuBuilder Menu { get; }

    public override void AddTo(ComponentBuilder cb)
        => cb.WithSelectMenu(Menu);
}