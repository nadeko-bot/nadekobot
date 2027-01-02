using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using Discord.Net.WebSockets;

namespace NadekoBot.Common.Fluxer;

/// <summary>The gateway connection to a Fluxer server, in the form that Discord.Net uses.</summary>
public sealed class FluxerSocket(string gateway, FluxerEvents events) : IWebSocketClient
{
    private const int RECEIVE_SIZE = 32 * 1024;
    private const int MAX_MESSAGE_SIZE = 64 * 1024 * 1024;

    // Discord.Net stops only on this code. On the other ones it tries again without an end.
    public const int STOP_CODE = 4006;

    // Messages can get lost while the bot connects, so a member must not know the time of it.
    private const int MIN_FRESH_SESSION_DELAY_MS = 30_000;
    private const int MAX_FRESH_SESSION_DELAY_MS = 180_000;

    // Each new session loads the members of all servers again, and a linked member does not need it at once.
    private const int MIN_FRESH_SESSION_GAP_MS = 600_000;

    // Fluxer drops more than 12 member requests in 10 seconds and says nothing about it.
    private const int MEMBER_REQUEST_GAP_MS = 1_000;

    private readonly SemaphoreSlim _connection = new(1, 1);
    private readonly SemaphoreSlim _sending = new(1, 1);
    private CancellationToken _parent = CancellationToken.None;
    private CancellationTokenSource? _cancel;
    private ClientWebSocket? _socket;
    private Task _receiving = Task.CompletedTask;
    private volatile bool _closing;
    private long _nextMemberRequest;
    private int _freshSessionPlanned;
    private volatile bool _isRestarting;
    private long _nextFreshSession;

#pragma warning disable CS0067 // Fluxer sends text only
    public event Func<byte[], int, int, Task>? BinaryMessage;
#pragma warning restore CS0067
    public event Func<string, Task>? TextMessage;
    public event Func<Exception, Task>? Closed;

    // The token goes in the first message, so no header of Discord.Net is necessary.
    public void SetHeader(string key, string value)
    {
    }

    public void SetCancelToken(CancellationToken cancelToken)
        => _parent = cancelToken;

    public async Task ConnectAsync(string host)
    {
        await _connection.WaitAsync();
        try
        {
            await CloseAsync(1000);
            _closing = false;
            _cancel = CancellationTokenSource.CreateLinkedTokenSource(_parent);
            _isRestarting = false;
            _socket = new();
            _socket.Options.KeepAliveInterval = TimeSpan.Zero;
            events.MemberLists.Pause();
            await _socket.ConnectAsync(new Uri(gateway + "?v=1&encoding=json"), _cancel.Token);
            _receiving = ReceiveAsync(_socket, _cancel.Token);
            _ = RequestMembersAsync(_cancel.Token);
        }
        finally
        {
            _connection.Release();
        }
    }

    public async Task DisconnectAsync(int closeCode = 1000)
    {
        await _connection.WaitAsync();
        try
        {
            await CloseAsync(closeCode);
        }
        finally
        {
            _connection.Release();
        }
    }

    public async Task SendAsync(byte[] data, int index, int count, bool isText)
    {
        var text = events.ToFluxer(Encoding.UTF8.GetString(data, index, count), out var isMemberRequest);
        if (text.Length > 0)
            await SendTextAsync(text, isMemberRequest, _cancel?.Token ?? CancellationToken.None);
    }

    private async Task SendTextAsync(string text, bool isMemberRequest, CancellationToken token)
    {
        if (isMemberRequest)
            await WaitForMemberRequestAsync(token);

        await _sending.WaitAsync(token);
        try
        {
            if (_socket is { State: WebSocketState.Open } socket)
                await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, token);
        }
        finally
        {
            _sending.Release();
        }
    }

    private Task WaitForMemberRequestAsync(CancellationToken cancel)
    {
        long before, mine;
        do
        {
            before = Volatile.Read(ref _nextMemberRequest);
            mine = Math.Max(before, Environment.TickCount64);
        } while (Interlocked.CompareExchange(ref _nextMemberRequest, mine + MEMBER_REQUEST_GAP_MS, before) != before);

        return Task.Delay((int)Math.Max(0, mine - Environment.TickCount64), cancel);
    }

    /// <summary>Connects again with a new session. Many calls together make one connection.</summary>
    public void StartFreshSession()
    {
        if (Interlocked.Exchange(ref _freshSessionPlanned, 1) == 0)
            _ = StartFreshSessionLaterAsync();
    }

    private async Task StartFreshSessionLaterAsync()
    {
        try
        {
            var delay = Random.Shared.Next(MIN_FRESH_SESSION_DELAY_MS, MAX_FRESH_SESSION_DELAY_MS);
            await Task.Delay((int)Math.Max(delay, _nextFreshSession - Environment.TickCount64));

            // With many servers, the lists need longer than the gap.
            var gap = Math.Max(MIN_FRESH_SESSION_GAP_MS, events.MemberLists.ServerCount * 2L * MEMBER_REQUEST_GAP_MS);
            _nextFreshSession = Environment.TickCount64 + gap;
            Volatile.Write(ref _freshSessionPlanned, 0);
            events.ForgetSession();

            // The receive loop sees the closed socket and tells Discord.Net, which then connects again.
            _isRestarting = true;
            _socket?.Abort();
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _freshSessionPlanned, 0);
            Log.Warning(ex, "Could not start a new Fluxer session");
        }
    }

    public void Dispose()
    {
        _closing = true;
        _cancel?.Cancel();
        _socket?.Dispose();
    }

    private async Task CloseAsync(int closeCode)
    {
        if (_socket is not { } socket)
            return;

        _closing = true;
        _socket = null;
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await socket.CloseOutputAsync((WebSocketCloseStatus)closeCode, string.Empty, timeout.Token);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            Log.Debug("The Fluxer gateway was already closed: {ErrorType}", ex.GetType().Name);
        }

        _cancel?.Cancel();
        socket.Dispose();
    }

    private async Task ReceiveAsync(ClientWebSocket socket, CancellationToken cancel)
    {
        // ConnectAsync must return before the first message arrives in Discord.Net.
        await Task.Yield();

        var buffer = ArrayPool<byte>.Shared.Rent(RECEIVE_SIZE);
        Exception? error = null;
        try
        {
            using var message = new MemoryStream();
            while (!cancel.IsCancellationRequested)
            {
                message.SetLength(0);
                ValueWebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer.AsMemory(0, RECEIVE_SIZE), cancel);
                    if (part.MessageType == WebSocketMessageType.Close)
                    {
                        error = Close(socket);
                        return;
                    }

                    message.Write(buffer, 0, part.Count);
                    if (message.Length > MAX_MESSAGE_SIZE)
                        throw new WebSocketException("A message of the Fluxer gateway is too large");
                } while (!part.EndOfMessage);

                foreach (var frame in events.ToBot(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length)))
                {
                    if (TextMessage is { } handler)
                        await handler(frame);
                }
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // DisconnectAsync and Dispose stop the loop this way.
        }
        catch (Exception ex)
        {
            // Discord.Net logs this one, and the trace of a planned restart looks like a fault.
            error = _isRestarting ? new WebSocketException("New session, because a member linked two accounts") : ex;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);

            // Discord.Net calls DisconnectAsync from this handler, so it must not run inside the loop of a closing socket.
            if (!_closing && Closed is { } closed)
                _ = RaiseClosedAsync(closed, error ?? new WebSocketException("The Fluxer gateway closed the connection"));
        }
    }

    private async Task RequestMembersAsync(CancellationToken cancel)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(MEMBER_REQUEST_GAP_MS));
            while (await timer.WaitForNextTickAsync(cancel))
            {
                if (events.TakeMemberRequest() is { } request)
                    await SendTextAsync(request, true, cancel);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            // A new connection asks for the members again.
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not ask Fluxer for the member lists");
        }
    }

    private static async Task RaiseClosedAsync(Func<Exception, Task> closed, Exception error)
    {
        await Task.Yield();
        try
        {
            await closed(error);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not report that the Fluxer gateway closed");
        }
    }

    private WebSocketClosedException Close(ClientWebSocket socket)
    {
        var code = (int)(socket.CloseStatus ?? WebSocketCloseStatus.Empty);
        var reason = socket.CloseStatusDescription;
        if (code is 4004 or 4010 or 4011 or 4012)
        {
            Log.Error("Fluxer refused the connection ({CloseCode} {Reason}). Check the Fluxer token in creds.yml", code, reason);
            code = STOP_CODE;
        }

        // Fluxer does not know the last event of the old session any more, so another try with it fails too.
        if (code == 4007)
            events.ForgetSession();

        return new(code, reason);
    }
}
