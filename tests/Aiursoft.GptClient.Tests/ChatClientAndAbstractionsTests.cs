using System.Net;
using System.Text;
using Aiursoft.GptClient.Abstractions;
using Aiursoft.GptClient.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;

namespace Aiursoft.GptClient.Tests;

[TestClass]
public class ChatClientAndAbstractionsTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            if (request.Content != null)
            {
                LastBody = await request.Content.ReadAsStringAsync(cancellationToken);
            }

            return await responder(request);
        }
    }

    [TestMethod]
    public void AddGptClientRegistersChatClientInServiceCollection()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<HttpClient>();
        services.AddGptClient();

        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<ChatClient>();
        Assert.IsNotNull(client);
    }

    [TestMethod]
    public async Task AskModelHandlesOpenAiResponseAndAuthorizationHeader()
    {
        var payload = new CompletionDataInternal
        {
            Id = "cmpl-1",
            Object = "chat.completion",
            Created = 1700000000,
            Model = "gpt-test",
            Usage = new UsageData
            {
                PromptTokens = 10,
                CompletionTokens = 20,
                TotalTokens = 30
            },
            Choices =
            [
                new ChoicesItemData
                {
                    Index = 0,
                    FinishReason = "stop",
                    Message = new MessageData
                    {
                        Role = "assistant",
                        Content = "<think>reasoning step</think>\nFinal Answer"
                    }
                }
            ]
        };

        var handler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json")
        }));
        using var http = new HttpClient(handler);
        var client = new ChatClient(http, NullLogger<ChatClient>.Instance);

        var result = await client.AskString("gpt-test", "http://localhost/v1/chat/completions", "secret-token", ["Hello", "World"], CancellationToken.None);

        Assert.IsNotNull(handler.LastRequest);
        Assert.AreEqual("Bearer secret-token", handler.LastRequest.Headers.Authorization?.ToString());
        Assert.IsNotNull(handler.LastBody);
        StringAssert.Contains(handler.LastBody, "gpt-test");
        Assert.AreEqual("reasoning step", result.GetThinkPart());
        Assert.AreEqual("Final Answer", result.GetAnswerPart());
        Assert.AreEqual("<think>reasoning step</think>\nFinal Answer", result.GetFullContent());
        Assert.AreEqual(30, result.Usage?.TotalTokens);
    }

    [TestMethod]
    public async Task AskModelHandlesOllamaMessageFallbackAndNullToken()
    {
        var payload = new CompletionDataInternal
        {
            Model = "llama3",
            Done = true,
            DoneReason = "stop",
            TotalDuration = 1000,
            LoadDuration = 100,
            PromptEvalCount = 5,
            PromptEvalDuration = 200,
            EvalCount = 15,
            EvalDuration = 700,
            Choices = [],
            Message = new MessageData
            {
                Role = "assistant",
                Content = "Plain answer without think tags"
            }
        };

        var handler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json")
        }));
        using var http = new HttpClient(handler);
        var client = new ChatClient(http, NullLogger<ChatClient>.Instance);

        var model = new OpenAiRequestModel
        {
            Model = "llama3",
            Stream = false,
            Messages = [new MessagesItem { Role = "user", Content = "Hi" }]
        };
        var result = await client.AskModel(model, "http://localhost/api/chat", null, CancellationToken.None);

        Assert.IsNull(handler.LastRequest?.Headers.Authorization);
        Assert.AreEqual(string.Empty, result.GetThinkPart());
        Assert.AreEqual("Plain answer without think tags", result.GetAnswerPart());
    }

    [TestMethod]
    public async Task AskModelRejectsStreamTrueEmptyResponseAndHttpErrors()
    {
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[],"message":null}""", Encoding.UTF8, "application/json")
        }));
        using var http = new HttpClient(handler);
        var client = new ChatClient(http, NullLogger<ChatClient>.Instance);

        // Stream == true is rejected
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            client.AskModel(new OpenAiRequestModel { Stream = true }, "http://localhost", null, CancellationToken.None));

        // Empty choices & empty message throws InvalidOperationException
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            client.AskModel(new OpenAiRequestModel { Messages = [new MessagesItem { Role = "user", Content = "q" }] }, "http://localhost", null, CancellationToken.None));

        // HTTP error preserves remote body in HttpRequestException message
        var errHandler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("rate limit exceeded", Encoding.UTF8, "text/plain")
        }));
        using var errHttp = new HttpClient(errHandler);
        var errClient = new ChatClient(errHttp, NullLogger<ChatClient>.Instance);
        var ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            errClient.AskModel(new OpenAiRequestModel { Messages = [new MessagesItem { Role = "user", Content = "q" }] }, "http://localhost", "tok", CancellationToken.None));
        StringAssert.Contains(ex.Message, "rate limit exceeded");
    }

    [TestMethod]
    public async Task AskStringStreamAndAskModelStreamHandleEdgeCasesWithoutMutatingCallerModel()
    {
        var sse = new StringBuilder();
        sse.Append(": keepalive comment\n\n");
        sse.Append("data: {\"choices\":[{\"delta\":{\"content\":\"\"}}]}\n\n");
        sse.Append("data: {\"choices\":[{\"delta\":{\"content\":\"Part1\"}}]}\n\n");
        sse.Append("data: {\"choices\":[{\"delta\":{\"content\":\"Part2\"}}]}\n\n");
        // Stream ends at EOF without [DONE]
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse.ToString(), Encoding.UTF8, "text/event-stream")
        }));
        using var http = new HttpClient(handler);
        var client = new ChatClient(http, NullLogger<ChatClient>.Instance);

        var originalModel = new OpenAiRequestModel
        {
            Model = "m1",
            Stream = false,
            Messages = [new MessagesItem { Role = "user", Content = "hi" }]
        };

        var parts = new List<string>();
        await foreach (var chunk in client.AskModelStream(originalModel, "http://localhost", "tok", CancellationToken.None))
        {
            parts.Add(chunk);
        }

        Assert.IsFalse(originalModel.Stream);
        CollectionAssert.AreEqual(new[] { "Part1", "Part2" }, parts);

        var stringStreamParts = new List<string>();
        await foreach (var chunk in client.AskStringStream("m1", "http://localhost", null, ["hello"], CancellationToken.None))
        {
            stringStreamParts.Add(chunk);
        }

        CollectionAssert.AreEqual(new[] { "Part1", "Part2" }, stringStreamParts);
    }

    [TestMethod]
    public void CompletionDataSetContentAndModelCloningAreIndependent()
    {
        var completion = new CompletionData();
        completion.SetContent("<THINK>a</THINK>b");
        Assert.AreEqual("a", completion.GetThinkPart());
        Assert.AreEqual("b", completion.GetAnswerPart());

        completion.SetContent("</think>reversed<think>");
        Assert.AreEqual(string.Empty, completion.GetThinkPart());
        Assert.AreEqual("</think>reversed<think>", completion.GetAnswerPart());

        var ollama = new OllamaRequestModel
        {
            Model = "qwen",
            Stream = false,
            Temperature = 0.7,
            PresencePenalty = 1,
            Think = true,
            ResponseFormat = new ResponseFormat { Type = "json_object" },
            Messages = [new MessagesItem { Role = "user", Content = "hi" }],
            Tools = [new ToolsItem { Type = "function", Function = new FunctionDefinition { Name = "fn" } }],
            Options = new OllamaRequestOptions
            {
                NumCtx = 8192,
                Temperature = 0.3f,
                TopP = 0.9f,
                TopK = 40,
                NumPredict = 512,
                RepeatPenalty = 1.1f,
                Stop = ["STOP"]
            }
        };

        var clonedOllama = ollama.CloneAsOllamaRequestModel();
        clonedOllama.Messages[0].Content = "mutated";
        clonedOllama.Options!.Stop![0] = "OTHER";
        clonedOllama.ResponseFormat!.Type = "text";

        Assert.AreEqual("hi", ollama.Messages[0].Content);
        Assert.AreEqual("STOP", ollama.Options.Stop![0]);
        Assert.AreEqual("json_object", ollama.ResponseFormat.Type);
        Assert.AreEqual(8192, clonedOllama.Options.NumCtx);
        Assert.AreEqual(0.3f, clonedOllama.Options.Temperature);
        Assert.AreEqual(0.9f, clonedOllama.Options.TopP);
        Assert.AreEqual(40, clonedOllama.Options.TopK);
        Assert.AreEqual(512, clonedOllama.Options.NumPredict);
        Assert.AreEqual(1.1f, clonedOllama.Options.RepeatPenalty);
        Assert.IsTrue(clonedOllama.Think);

        var clonedOpenAi = ollama.CloneAsOpenAiRequestModel();
        clonedOpenAi.Messages[0].Content = "changed";
        Assert.AreEqual("hi", ollama.Messages[0].Content);
    }
}
