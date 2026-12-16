using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed class ChatClient
{
    // This key stays inside the MCP process. A caller cannot choose a different sender per message.
    private readonly string client = Guid.NewGuid().ToString("N");
    internal static readonly JsonElement Definition = LoadDefinition();

    private static JsonElement LoadDefinition()
    {
        using var stream = typeof(ChatClient).Assembly.GetManifestResourceStream("function-tools.json")!;
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == "agent_terminal_chat").Clone();
    }

    private static bool IsRoom(string id) => Regex.IsMatch(id, @"\A[a-f0-9]{12}\z");

    public async Task<object> CallAsync(JsonElement arguments)
    {
        ChatResult result;
        try { result = await ExecuteAsync(arguments); }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            result = new(false, "Room unavailable. Check the bridge window. Read before retrying a send.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            result = new(false, "Invalid chat arguments or response.");
        }
        var structuredContent = JsonSerializer.SerializeToElement(result, ChatBridge.Json);
        return new { content = new[] { new { type = "text", text = structuredContent.GetRawText() } },
            structuredContent, isError = !result.Ok };
    }

    private async Task<ChatResult> ExecuteAsync(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("action", out var operation))
            return new(false, "Missing chat action.");
        string? action = operation.GetString();
        if (action is not ("list" or "join" or "send" or "read" or "close"))
            return new(false, "Unsupported chat action.");
        foreach (var property in args.EnumerateObject())
        {
            bool allowed = property.Name switch
            {
                "action" => true,
                "room" => action != "list",
                "role" => action == "join",
                "after" => action is "read" or "send",
                "text" or "final" => action == "send",
                "waitSeconds" => action == "read",
                _ => false
            };
            if (!allowed) return new(false, "Unexpected field for this action.");
        }
        if (action == "list")
        {
            string prefix = ChatBridge.Prefix;
            var rooms = Directory.EnumerateFileSystemEntries(@"\\.\pipe\").Select(Path.GetFileName)
                .Where(n => n != null && n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(n => n![prefix.Length..]).Where(IsRoom).Order().ToArray();
            return new(true, Rooms: rooms);
        }
        if (!args.TryGetProperty("room", out var roomNode) || roomNode.GetString() is not { } room || !IsRoom(room))
            return new(false, "Use a room ID from list.");
        int wait = args.TryGetProperty("waitSeconds", out var w) ? w.GetInt32() : 0;
        if (wait is < 0 or > 20) return new(false, "Wait must be between 0 and 20 seconds.");
        var request = new ChatRequest(client, action,
            args.TryGetProperty("role", out var role) ? role.GetString() : null,
            args.TryGetProperty("after", out var cursor) ? cursor.GetInt32() : null,
            args.TryGetProperty("text", out var text) ? text.GetString() : null,
            args.TryGetProperty("final", out var final) && final.GetBoolean());
        if (request.Text?.Length > ChatBridge.MaxChars) return new(false, $"Message exceeds {ChatBridge.MaxChars} characters.");
        string line = JsonSerializer.Serialize(request, ChatBridge.Json);
        var clock = Stopwatch.StartNew();
        string? initial = null;
        while (true)
        {
            var result = await ExchangeAsync(room, line);
            initial ??= result.State;
            if (!result.Ok || result.State is not ("waiting" or "open") || result.State != initial ||
                result.Messages?.Length > 0 || clock.Elapsed.TotalSeconds >= wait ||
                result.Next == result.Role)
                return result;
            await Task.Delay(350);
        }
    }

    private static async Task<ChatResult> ExchangeAsync(string room, string line)
    {
        using var timeout = new CancellationTokenSource(4000);
        await using var pipe = new NamedPipeClientStream(".", ChatBridge.Prefix + room, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(1500, timeout.Token);
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
        await writer.WriteLineAsync(line.AsMemory(), timeout.Token);
        string response = await reader.ReadLineAsync(timeout.Token) ?? throw new IOException();
        return JsonSerializer.Deserialize<ChatResult>(response, ChatBridge.Json) ?? throw new IOException();
    }
}
