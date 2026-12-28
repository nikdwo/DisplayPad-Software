using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DisplayPad.Agent;
using DisplayPad.Host.Services;
using DisplayPad.Shared.Dto;
using DisplayPad.Shared.Models;
using Xunit;

namespace DisplayPad.Agent.Tests;

public sealed class ProgramLaunchAgentTests
{
    [Theory]
    [InlineData(KeyActionType.Hotkey, "", "hotkey,type")]
    [InlineData(KeyActionType.Command, "", "commandLine,type,workingDirectory")]
    [InlineData(KeyActionType.LaunchProgram, "test.exe", "programArguments,programPath,type,workingDirectory")]
    [InlineData(KeyActionType.LaunchProgram, "test.LNK", "programPath,type")]
    public async Task RemotePayloadOnlyContainsActiveFieldsAndFitsAgentLimit(KeyActionType type, string path, string fields)
    {
        byte[]? body = null;
        using var client = new ActionDispatcher(_ => new HttpClient(new StubHandler(async request =>
        {
            if (request.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = JsonContent.Create(new PingResponse { SupportsProgramLaunch = true }) };
            body = await request.Content!.ReadAsByteArrayAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new ExecuteResponse { Success = true }) };
        })));
        client.Configure("test.invalid", 5599, "test-token", new string('1', 64));
        var result = await client.ExecuteAsync(new KeyAction
        {
            Type = type, Hotkey = "F4", ProgramPath = path, ProgramArguments = new string('ü', 8192),
            CommandLine = new string('ä', 8192), WorkingDirectory = new string('ö', 1024),
            ObsParameter = "Private scene", NvidiaFunction = "DVRSave"
        });
        Assert.True(result.Success);
        Assert.NotNull(body);
        Assert.True(body.Length <= AgentWebApplication.MaximumBodyBytes);
        using var doc = JsonDocument.Parse(body);
        var action = doc.RootElement.GetProperty("action");
        Assert.Equal(fields, string.Join(",", action.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));
        Assert.Equal(type.ToString(), action.GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingAgentWhileCapabilityCheckIsPendingNeverForwardsTheAction(bool removeFingerprint)
    {
        var ping = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<string>();
        using var client = new ActionDispatcher(_ => new HttpClient(new StubHandler(request =>
        {
            requests.Add(request.RequestUri!.AbsoluteUri);
            return ping.Task;
        })));
        client.Configure("a.invalid", 5599, "first", new string('1', 64));
        var launch = client.ExecuteAsync(new KeyAction { Type = KeyActionType.LaunchProgram });
        Assert.False(launch.IsCompleted);
        client.Configure("b.invalid", 5599, "second", removeFingerprint ? "" : new string('2', 64));
        ping.SetResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new PingResponse { SupportsProgramLaunch = true })
        });
        var result = await launch;
        Assert.False(result.Success);
        Assert.Equal(OperationErrorCode.RemoteConnectionChanged, result.ErrorCode);
        Assert.Equal("https://a.invalid:5599/ping", Assert.Single(requests));
    }

    [Theory]
    [InlineData("WORKSTATION:5599", "workstation")]
    [InlineData("https://WORKSTATION:5599", "workstation")]
    [InlineData(" 127.0.0.1 ", "127.0.0.1")]
    [InlineData("pc.example", "pc.example")]
    [InlineData("::1", "[::1]")]
    [InlineData("[::1]:5599", "[::1]")]
    public void AgentAddressesContainExactlyOnePort(string input, string host)
    {
        Assert.True(ActionDispatcher.TryGetAddress(input, 5599, out var address));
        Assert.Equal($"https://{host}:5599/", address.AbsoluteUri);
    }

    [Theory]
    [InlineData("WORKSTATION:5599:5599")]
    [InlineData("WORKSTATION:123")]
    [InlineData("a b")]
    [InlineData("http://pc")]
    [InlineData("pc/path")]
    [InlineData("user@pc")]
    [InlineData("")]
    public async Task MalformedSavedAddressDisablesPingAndExecution(string host)
    {
        using var client = new ActionDispatcher(_ => throw new InvalidOperationException("No valid destination"));
        client.Configure(host, 5599, "token", new string('a', 64));
        Assert.Null(await client.PingAsync());
        var result = await client.ExecuteAsync(new KeyAction { Type = KeyActionType.Hotkey });
        Assert.Equal(OperationErrorCode.RemoteInvalidAddress, result.ErrorCode);
    }

    [Fact]
    public async Task InvalidPingResponseDoesNotEscapeTheStatusTimer()
    {
        using var client = new ActionDispatcher(_ => new HttpClient(new StubHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("invalid") }))));
        client.Configure("test.invalid", 5599, "token", new string('a', 64));
        Assert.Null(await client.PingAsync());
    }

    [Theory]
    [InlineData("{\"status\":\"ok\"}", 200, OperationErrorCode.AgentProgramUpdateRequired)]
    [InlineData("{\"supportsProgramLaunch\":false}", 200, OperationErrorCode.AgentProgramUpdateRequired)]
    [InlineData("{\"supportsProgramLaunch\":true}", 200, OperationErrorCode.None)]
    [InlineData("not json", 200, OperationErrorCode.RemoteNetworkError)]
    [InlineData("null", 200, OperationErrorCode.RemoteNetworkError)]
    [InlineData("{}", 401, OperationErrorCode.RemoteHttpError)]
    public async Task CapabilityCheckProtectsOlderAgentsWithoutBlockingExistingCommands(
        string pingJson, int pingStatus, OperationErrorCode expected)
    {
        int pingCalls = 0, executeCalls = 0;
        KeyAction? received = null;
        using var http = new HttpClient(new StubHandler(async request =>
        {
            Assert.Equal("https", request.RequestUri!.Scheme);
            Assert.Equal("test-token", Assert.Single(request.Headers.GetValues("X-Auth-Token")));
            if (request.RequestUri.AbsolutePath == "/ping")
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                pingCalls++;
                return new HttpResponseMessage((HttpStatusCode)pingStatus)
                    { Content = new StringContent(pingJson, Encoding.UTF8, "application/json") };
            }
            Assert.Equal("/execute", request.RequestUri.AbsolutePath);
            Assert.Equal(HttpMethod.Post, request.Method);
            executeCalls++;
            received = (await request.Content!.ReadFromJsonAsync<ExecuteRequest>())!.Action;
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new ExecuteResponse { Success = true }) };
        }));
        using var client = new ActionDispatcher(_ => http);
        client.Configure("test.invalid", 5599, "test-token", new string('1', 64));
        var result = await client.ExecuteAsync(new KeyAction
        {
            Type = KeyActionType.LaunchProgram, ProgramPath = "C:\\My App\\app.exe",
            ProgramArguments = "--name \"two words\"", WorkingDirectory = "D:\\Work"
        });
        Assert.Equal(expected, result.ErrorCode);
        Assert.Equal(expected == OperationErrorCode.None, result.Success);
        Assert.Equal(1, pingCalls);
        Assert.Equal(expected == OperationErrorCode.None ? 1 : 0, executeCalls);
        if (result.Success)
        {
            Assert.Equal(KeyActionType.LaunchProgram, received!.Type);
            Assert.Equal("C:\\My App\\app.exe", received.ProgramPath);
            Assert.Equal("--name \"two words\"", received.ProgramArguments);
            Assert.Equal("D:\\Work", received.WorkingDirectory);
        }

        Assert.True((await client.ExecuteAsync(new KeyAction
            { Type = KeyActionType.Command, CommandLine = "echo unchanged" })).Success);
        Assert.Equal(1, pingCalls);
        Assert.Equal(KeyActionType.Command, received!.Type);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
