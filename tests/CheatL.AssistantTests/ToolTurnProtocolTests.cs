using System.Net;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;
using CheatL.Assistant.AgentTools;

namespace CheatL.AssistantTests;

internal static class ToolTurnProtocolTests
{
    sealed class Bytes(byte[] data) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(1, count));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(1, buffer.Length)]);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
            => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
    }

    sealed class Transport(Func<HttpRequestMessage, Task<string>> provider) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string body = await provider(request);
            var content = new StreamContent(new Bytes(Encoding.UTF8.GetBytes(body)));
            content.Headers.ContentType = new(body.StartsWith("data:", StringComparison.Ordinal) ? "text/event-stream" : "application/json");
            return new(HttpStatusCode.OK) { Content = content };
        }
    }

    internal static async Task Run(Action<bool, string> check)
    {
        var connection = new AiConnection("https://example.invalid/v1", "mock", "synthetic-only", true);
        var draft = AiDraft.Create(false, "explain", "fixture");
        var options = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        string Chunk(string s, string? finish = null) => "data: " + JsonSerializer.Serialize(new
        {
            id = "turn", @object = "chat.completion.chunk", created = 1, model = "mock",
            choices = new[] { new { index = 0, delta = new { role = "assistant", content = s }, finish_reason = finish } }
        }, options) + "\r\n\r\n";
        const string call = """<tool_call>{"name":"ttc_inspect_save_summary","arguments":{"label":"雪山🏔"}}</tool_call>""";
        string stream = Chunk(call[..17]) + Chunk(call[17..60]) + Chunk(call[60..], "stop") + "data: [DONE]\r\n\r\n";
        var parts = new List<string>();
        var text = await AssistantClient.SendAsync(connection, draft, parts.Add, default, new Transport(_ => Task.FromResult(stream)));
        check(text.Text == call && !text.Limited && parts.Last() == call, "one-byte UTF-8 SSE reads rebuild split tool JSON");
        using var cts = new CancellationTokenSource();
        try
        {
            await AssistantClient.SendAsync(connection, draft, _ => cts.Cancel(), cts.Token, new Transport(_ => Task.FromResult(stream)));
            check(false, "mid-stream cancel");
        }
        catch (OperationCanceledException) { check(cts.IsCancellationRequested, "mid-stream cancel propagated"); }
        var blocked = await AssistantClient.SendAsync(connection, draft, null, default,
            new Transport(_ => Task.FromResult(Chunk(call, "length") + "data: [DONE]\n\n")));
        check(blocked.Limited, "complete-looking tool payload with length stop remains limited");

        string model = LocalTrainerTranslator.ActiveModel;
        string resident = JsonSerializer.Serialize(new { models = new[] { new { name = model } } });
        string Done(bool done) => JsonSerializer.Serialize(new { model, done, done_reason = "stop",
            message = new { role = "assistant", content = """{"0":"金币"}""" } }, options);
        var field = new TrainerTranslationField("godot", "actor", "balance", "Int32", PackContext: "wallet");
        using var translation = new LocalTrainerTranslator(handler: new Transport(r =>
            Task.FromResult(r.RequestUri!.AbsolutePath == "/api/ps" ? resident : Done(true))));
        check(await translation.TranslatePendingAsync([field]) && translation.CachedTranslation(field) == "金币",
            "one-byte Ollama-compatible envelope");
        check(translation.CachedTranslation(field with { PackContext = "other" }) == null, "pack-scoped memory cache");
        using var truncated = new LocalTrainerTranslator(handler: new Transport(r =>
            Task.FromResult(r.RequestUri!.AbsolutePath == "/api/ps" ? resident : Done(false))));
        check(!await truncated.TranslatePendingAsync([field]) && truncated.CachedTranslation(field) == null, "unfinished local reply never cached");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var delayed = new LocalTrainerTranslator(handler: new Transport(r =>
        {
            if (r.RequestUri!.AbsolutePath == "/api/ps") return Task.FromResult(resident);
            entered.TrySetResult();
            return wait.Task;
        }));
        try
        {
            var pending = delayed.TranslatePendingAsync([field]);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            LocalTrainerTranslator.ActiveModel = "another-fixture";
            wait.SetResult(Done(true));
            check(!await pending, "changed model retires in-flight local response");
        }
        finally { LocalTrainerTranslator.ActiveModel = model; }
        check(delayed.CachedTranslation(field) == null, "switching back does not revive stale response");
        var temp = Directory.CreateTempSubdirectory("scoped-cache-");
        try
        {
            string file = Path.Combine(temp.FullName, "cache.json");
            var cache = new LocalAiCacheStore(file);
            cache.SetTranslation(model, field, "金币", persistNow: true);
            var other = new LocalAiCacheStore(file);
            check(other.TryGetTranslation(model, field, out var label) && label == "金币"
                && !other.TryGetTranslation(model, field with { PackContext = "other" }, out _)
                && !other.TryGetTranslation("different", field, out _), "model and resource context isolated on disk");
        }
        finally { temp.Delete(true); }

        var dispatcher = new TtcToolDispatcher();
        var delayedRead = new TaskCompletionSource<string>();
        const string inspect = "ttc_inspect_save_summary";
        dispatcher.RegisterReadOnlyHandler(inspect, (_,_) => delayedRead.Task);
        var old = dispatcher.DispatchFromModelAsync(new("old", inspect, "{}"));
        dispatcher.ResetTurnBudget();
        delayedRead.SetResult("""{"ok":true}""");
        check((await old).Status == TtcToolExecutionStatus.Rejected && dispatcher.ReadOnlyStepsUsed == 0,
            "stale successful handler cannot enter the new turn");
    }
}
