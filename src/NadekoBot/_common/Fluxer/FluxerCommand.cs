namespace NadekoBot.Common.Fluxer;

/// <summary>The command which makes the current request to Fluxer. The background work of the bot has none.</summary>
public sealed class FluxerCommand
{
    private static readonly AsyncLocal<FluxerCommand?> _current = new();

    private volatile bool _needsTwoFactor;
    private volatile bool _hasEnded;

    // A game which a command starts keeps this value, and is background work when the command has ended.
    public static FluxerCommand? Current
        => _current.Value is { _hasEnded: false } command ? command : null;

    /// <summary>Fluxer refused a request of this command, because the owner of the bot has no two-factor authentication.</summary>
    public bool NeedsTwoFactor
        => _needsTwoFactor;

    /// <summary>Lasts until the async method which calls this ends.</summary>
    public static FluxerCommand Start()
        => _current.Value = new();

    public void End()
        => _hasEnded = true;

    public void RefuseWithoutTwoFactor()
        => _needsTwoFactor = true;
}
