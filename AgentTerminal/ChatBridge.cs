using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

internal sealed record ChatRequest(string Client, string Action, string? Role, int? After, string? Text, bool Final);
internal sealed record ChatMessage(int Id, string From, string Text, DateTimeOffset SentAt);
internal sealed record ChatBudget(int TotalMessages, int MaxMessagesForYou, int MaxCharsPerMessage, string Guidance);
internal sealed record ChatResult(bool Ok, string? Error = null, string? Room = null, string? Role = null,
    string? State = null, int LastId = 0, int Remaining = 0, string? Next = null,
    DateTimeOffset? Deadline = null, ChatMessage[]? Messages = null, string[]? Rooms = null, ChatBudget? Budget = null);

// One process owns one finite conversation. There is no reset operation on the pipe.
internal sealed class ChatBridge(int turns, int seconds)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const int MaxChars = 4096;
    internal static string Prefix => $"GolemInc.AgentChat.{Environment.UserName}.";
    private readonly string room = Guid.NewGuid().ToString("N")[..12];
    private readonly Dictionary<string, string> roles = new();
    private readonly List<ChatMessage> messages = [];
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(seconds);
    private string? closed;
    private TimeSpan closedAt;

    public static async Task<int> HostAsync(string[] args)
    {
        int turns = 6, seconds = 600;
        for (int i = 0; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out int value))
                throw new ArgumentException("Expected --turns 2-12 or --seconds 1-900.");
            switch (args[i])
            {
                case "--turns" when value is >= 2 and <= 12: turns = value; break;
                case "--seconds" when value is >= 1 and <= 900: seconds = value; break;
                default: throw new ArgumentException("Expected --turns 2-12 or --seconds 1-900.");
            }
        }
        var bridge = new ChatBridge(turns, seconds);
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try { await bridge.ListenAsync(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { bridge.Close("interrupted"); }
        return 0;
    }

    private void Close(string reason)
    {
        if (closed != null) return;
        closed = reason;
        closedAt = clock.Elapsed;
        Console.WriteLine($"[closed: {reason}] {messages.Count}/{turns} messages.");
    }

    private void CheckDeadline()
    {
        if (clock.Elapsed >= TimeSpan.FromSeconds(seconds)) Close("expired");
    }

    private async Task ListenAsync(CancellationToken stop)
    {
        await using var pipe = new NamedPipeServerStream(Prefix + room, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        if (!Console.IsOutputRedirected) Console.Title = $"AgentTerminal v{AgentTerminalApp.Version} · Chat {room}";
        Console.WriteLine($"AgentTerminal v{AgentTerminalApp.Version} | room {room} | {turns} messages | {seconds}s | Ctrl+C to stop");
        Console.WriteLine("Join from Codex and Claude Code with agent_terminal_chat. Either can speak first.");
        // Serialize state transitions here. Waiting readers poll from their own MCP processes.
        while (!stop.IsCancellationRequested)
        {
            CheckDeadline();
            if (closed != null && clock.Elapsed - closedAt >= TimeSpan.FromSeconds(60)) break;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(1000);
            try
            {
                await pipe.WaitForConnectionAsync(timeout.Token);
                timeout.CancelAfter(3000);
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                string? line = await reader.ReadLineAsync(timeout.Token);
                if (line == null) continue;
                var request = JsonSerializer.Deserialize<ChatRequest>(line, Json);
                if (request == null || string.IsNullOrEmpty(request.Client)) continue;
                var result = Handle(request);
                await writer.WriteLineAsync(JsonSerializer.Serialize(result, Json).AsMemory(), timeout.Token);
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
            catch (IOException) { } // Disconnected callers can recover via a cursor read.
            catch (JsonException) { }
            finally { if (pipe.IsConnected) pipe.Disconnect(); }
        }
    }

    private ChatResult Handle(ChatRequest request)
    {
        CheckDeadline();
        roles.TryGetValue(request.Client, out string? role);
        if (request.Action == "join")
        {
            if (request.Role is not ("codex" or "claude")) return new(false, "Choose codex or claude.");
            if (role == null)
            {
                if (closed != null) return new(false, $"Room closed: {closed}.");
                if (roles.ContainsValue(request.Role)) return new(false, "Role already joined.");
                roles.Add(request.Client, role = request.Role);
                Console.WriteLine($"[{role} joined]");
            }
            else if (role != request.Role) return new(false, "This connection already joined another role.");
        }
        if (role == null) return new(false, "Join this room first.");
        int cursor = request.After ?? 0;
        if (cursor < 0 || cursor > messages.Count) return new(false, "Invalid message cursor.");
        string? Next() => messages.Count == 0 ? null : messages[^1].From == "codex" ? "claude" : "codex";
        ChatResult Snapshot(string? error = null)
        {
            int remaining = closed == null ? turns - messages.Count : 0;
            string? next = closed == null ? Next() : null;
            // With an odd budget, the first speaker gets the extra turn.
            int mine = (remaining + (next == null || next == role ? 1 : 0)) / 2;
            string guidance = mine switch
            {
                0 when closed != null => "Closed. Stop here.",
                0 => "No sends left for you. Read the final reply, then stop.",
                1 => "One send left for you. Include the key findings, uncertainties and any essential handoff in that message.",
                _ => "Shared limit. Prioritize key facts and uncertainties. Pass the available reply budget to any relay recipient."
            };
            return new(error == null, error, room, role,
                closed ?? (roles.Count < 2 ? "waiting" : "open"), messages.Count, remaining,
                next, deadline, messages.Skip(cursor).ToArray(), Budget: new(turns, mine, MaxChars, guidance));
        }

        switch (request.Action)
        {
            case "join" or "read": return Snapshot();
            case "close":
                Close($"ended by {role}");
                return Snapshot();
            case "send":
                if (closed != null) return Snapshot("Room closed.");
                if (roles.Count != 2) return Snapshot("Wait for the other participant.");
                if (request.After != messages.Count) return Snapshot("Stale reply. Read the latest message.");
                if (Next() == role || messages.Count == 0)
                {
                    if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > MaxChars)
                        return Snapshot($"Send 1 to {MaxChars} characters.");
                    var message = new ChatMessage(messages.Count + 1, role, request.Text, DateTimeOffset.UtcNow);
                    messages.Add(message);
                    // Quote control characters so peer text cannot rewrite the visible transcript.
                    Console.WriteLine($"[{message.SentAt:HH:mm:ss} UTC] [{message.Id}/{turns}] {role} > {JsonSerializer.Serialize(message.Text)}");
                    if (request.Final) Close("final");
                    else if (messages.Count == turns) Close("limit");
                    return Snapshot();
                }
                return Snapshot("Wait for the other participant's turn.");
            default: return new(false, "Unknown chat action.");
        }
    }
}
