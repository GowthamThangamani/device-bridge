using System.Net;
using System.Text;
using System.Text.Json;
using AgentBridge.Windows.Services;
using Xunit;

namespace AgentBridge.Windows.Tests;

[Collection("Environment variable tests")]
public sealed class OpenAiDesktopPlannerTests
{
    [Fact]
    public async Task UsesCompletedResponseInsteadOfConcatenatedStreamDeltas()
    {
        const string completedAction = """
            {"action":"done","x":null,"y":null,"button":null,"text":null,"key":null,"delta":null,"question":null,"summary":"Saved.","reason":null}
            """;
        var events = new object[]
        {
            new { type = "response.output_text.delta", delta = "{}" },
            new { type = "response.output_text.delta", delta = "{\"action\":\"click\"}" },
            new
            {
                type = "response.completed",
                response = new
                {
                    status = "completed",
                    output = new[]
                    {
                        new
                        {
                            content = new[]
                            {
                                new { type = "output_text", text = completedAction }
                            }
                        }
                    }
                }
            }
        };
        var eventStream = string.Join(
            "\n\n",
            events.Select(value => $"data: {JsonSerializer.Serialize(value)}")) + "\n\n";
        var originalApiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-api-key");

        try
        {
            using var httpClient = new HttpClient(new EventStreamHandler(eventStream));
            var planner = new OpenAiDesktopPlanner(httpClient);
            var result = await planner.PlanActionAsync(
                new DesktopActionPrompt("instructions", "input"),
                new byte[] { 1, 2, 3 },
                null,
                CancellationToken.None);

            Assert.Equal("{\"action\":\"done\",\"summary\":\"Saved.\"}", result);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", originalApiKey);
        }
    }

    [Fact]
    public async Task LogsRawIncompleteResponseEventBeforeRejectingPlan()
    {
        const string incompleteEvent =
            """data: {"type":"response.incomplete","response":{"status":"incomplete","incomplete_details":{"reason":"max_output_tokens"}}}""";
        var responseLog = new List<string>();
        var originalApiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-api-key");

        try
        {
            using var httpClient = new HttpClient(new EventStreamHandler(incompleteEvent + "\n\n"));
            var planner = new OpenAiDesktopPlanner(httpClient);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                planner.PlanActionAsync(
                    new DesktopActionPrompt("instructions", "input"),
                    new byte[] { 1, 2, 3 },
                    null,
                    CancellationToken.None,
                    responseLog.Add));

            Assert.Contains(incompleteEvent, responseLog);
            Assert.Contains(responseLog, line => line.Contains("HTTP 200", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", originalApiKey);
        }
    }

    [Fact]
    public async Task LogsHttpErrorResponseBody()
    {
        const string errorBody = """{"error":{"code":"rate_limit_exceeded"}}""";
        var responseLog = new List<string>();
        var originalApiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-api-key");

        try
        {
            using var httpClient = new HttpClient(
                new EventStreamHandler(errorBody, HttpStatusCode.TooManyRequests));
            var planner = new OpenAiDesktopPlanner(httpClient);

            await Assert.ThrowsAsync<HttpRequestException>(() =>
                planner.PlanActionAsync(
                    new DesktopActionPrompt("instructions", "input"),
                    new byte[] { 1, 2, 3 },
                    null,
                    CancellationToken.None,
                    responseLog.Add));

            Assert.Contains(errorBody, responseLog);
            Assert.Contains(responseLog, line => line.Contains("HTTP 429", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", originalApiKey);
        }
    }

    private sealed class EventStreamHandler(
        string eventStream,
        HttpStatusCode statusCode = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(
                    eventStream,
                    Encoding.UTF8,
                    statusCode == HttpStatusCode.OK ? "text/event-stream" : "application/json")
            });
    }
}
