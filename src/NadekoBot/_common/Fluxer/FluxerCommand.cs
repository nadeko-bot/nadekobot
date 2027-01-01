namespace NadekoBot.Common.Fluxer;

/// <summary>The command which makes the current request to Fluxer. The background work of the bot has none.</summary>
public sealed class FluxerCommand
{
    private static readonly AsyncLocal<FluxerCommand?> _current = new();

    private volatile bool _needsTwoFactor;

    public static FluxerCommand? Current
        => _current.Value;

    /// <summary>Fluxer refused a request of this command, because the owner of the bot has no two-factor authentication.</summary>
    public bool NeedsTwoFactor
        => _needsTwoFactor;

    /// <summary>Lasts until the async method which calls this ends.</summary>
    public static FluxerCommand Start()
        => _current.Value = new();

    public void RefuseWithoutTwoFactor()
        => _needsTwoFactor = true;
}
