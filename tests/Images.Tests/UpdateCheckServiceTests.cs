using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using Images.Services;

namespace Images.Tests;

[Collection("TimingSensitive")]
public sealed class UpdateCheckServiceTests
{
    [Fact]
    public async Task CheckAsync_WhenNewerTrustedReleaseExists_ReturnsUpdate()
    {
        using var http = ClientReturningJson("""
            {
              "tag_name": "v99.0.0",
              "html_url": "https://github.com/SysAdminDoc/Images/releases/tag/v99.0.0"
            }
            """);

        var result = await UpdateCheckService.CheckAsync(http, FixedClock());

        Assert.True(result.NewerAvailable);
        Assert.Equal("v99.0.0", result.LatestTag);
        Assert.Equal("https://github.com/SysAdminDoc/Images/releases/tag/v99.0.0", result.LatestHtmlUrl);
        Assert.Null(result.Error);
        Assert.True(result.ShouldUpdateLastChecked);
    }

    [Fact]
    public async Task CheckAsync_WhenReleaseIsCurrent_ReturnsNoUpdate()
    {
        using var http = ClientReturningJson($$"""
            {
              "tag_name": "v{{AppInfo.Current.DisplayVersion}}",
              "html_url": "https://github.com/SysAdminDoc/Images/releases/latest"
            }
            """);

        var result = await UpdateCheckService.CheckAsync(http, FixedClock());

        Assert.False(result.NewerAvailable);
        Assert.Equal($"v{AppInfo.Current.DisplayVersion}", result.LatestTag);
        Assert.Null(result.Error);
        Assert.True(result.ShouldUpdateLastChecked);
    }

    [Fact]
    public async Task CheckAsync_WhenReleaseNotesAreLong_StillReadsTheTag()
    {
        var notes = new string('n', 200 * 1024);
        using var http = ClientReturningJson($$"""
            {
              "tag_name": "v99.0.0",
              "html_url": "https://github.com/SysAdminDoc/Images/releases/tag/v99.0.0",
              "body": "{{notes}}"
            }
            """);

        var result = await UpdateCheckService.CheckAsync(http, FixedClock());

        Assert.Null(result.Error);
        Assert.True(result.NewerAvailable);
        Assert.Equal("v99.0.0", result.LatestTag);
    }

    [Fact]
    public async Task CheckAsync_WhenContentLengthIsUnknown_RecordsActualBytesRead()
    {
        var json = """
            {
              "tag_name": "v99.0.0",
              "html_url": "https://github.com/SysAdminDoc/Images/releases/tag/v99.0.0"
            }
            """;
        var previousMarshalling = NetworkEgressService.DisableDispatcherMarshallingForTests;
        NetworkEgressService.DisableDispatcherMarshallingForTests = true;
        NetworkEgressService.Clear();
        using var http = ClientReturning(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnknownLengthJsonContent(json)
        });

        try
        {
            var result = await UpdateCheckService.CheckAsync(http, FixedClock());

            Assert.True(result.NewerAvailable);
            var entry = Assert.Single(NetworkEgressService.Entries, entry =>
                entry.Purpose == "Update check (GitHub Releases API)");
            Assert.Equal(Encoding.UTF8.GetByteCount(json), entry.Bytes);
        }
        finally
        {
            NetworkEgressService.Clear();
            NetworkEgressService.DisableDispatcherMarshallingForTests = previousMarshalling;
        }
    }

    [Fact]
    public async Task CheckAsync_WhenReleaseUrlIsUntrusted_FallsBackToLatestReleaseUrl()
    {
        using var http = ClientReturningJson("""
            {
              "tag_name": "v99.0.0",
              "html_url": "https://example.com/malware"
            }
            """);

        var result = await UpdateCheckService.CheckAsync(http, FixedClock());

        Assert.True(result.NewerAvailable);
        Assert.Equal("https://github.com/SysAdminDoc/Images/releases/latest", result.LatestHtmlUrl);
    }

    [Fact]
    public async Task CheckAsync_WhenHttpFails_ReturnsCompletedErrorForThrottle()
    {
        using var http = ClientReturning(new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var result = await UpdateCheckService.CheckAsync(http, FixedClock());

        Assert.False(result.NewerAvailable);
        Assert.Equal("HTTP 500", result.Error);
        Assert.True(result.ShouldUpdateLastChecked);
    }

    [Fact]
    public async Task CheckAsync_WhenPayloadHasNoTag_ReturnsCompletedErrorForThrottle()
    {
        using var http = ClientReturningJson("{}");

        var result = await UpdateCheckService.CheckAsync(http, FixedClock());

        Assert.Equal("no tag in response", result.Error);
        Assert.True(result.ShouldUpdateLastChecked);
    }

    [Fact]
    public async Task CheckAsync_WhenNetworkFails_DoesNotUpdateLastChecked()
    {
        using var http = ClientThrowing(new HttpRequestException("offline"));

        var result = await UpdateCheckService.CheckAsync(http, FixedClock());

        Assert.StartsWith("network: offline", result.Error);
        Assert.False(result.ShouldUpdateLastChecked);
    }

    [Fact]
    public async Task CheckAsync_WhenTimedOut_DoesNotUpdateLastChecked()
    {
        using var http = ClientThrowing(new TaskCanceledException("slow"));

        var result = await UpdateCheckService.CheckAsync(http, FixedClock());

        Assert.Equal("timed out", result.Error);
        Assert.False(result.ShouldUpdateLastChecked);
    }

    [Fact]
    public void RecordLastCheckedIfAppropriate_WritesOnlyForCompletedChecks()
    {
        var recorded = new List<DateTime?>();
        var now = new DateTime(2026, 5, 5, 12, 0, 0, DateTimeKind.Utc);
        var completed = new UpdateCheckService.CheckResult(false, null, null, null, true);
        var transient = new UpdateCheckService.CheckResult(false, null, null, "timed out", false);

        UpdateCheckService.RecordLastCheckedIfAppropriate(completed, recorded.Add, () => now);
        UpdateCheckService.RecordLastCheckedIfAppropriate(transient, recorded.Add, () => now.AddHours(1));

        Assert.Equal([now], recorded);
    }

    [Fact]
    public void IsDueForBackgroundCheck_UsesOptInAndTwentyFourHourWindow()
    {
        var now = new DateTime(2026, 5, 5, 12, 0, 0, DateTimeKind.Utc);

        Assert.False(UpdateCheckService.IsDueForBackgroundCheck(false, null, now));
        Assert.True(UpdateCheckService.IsDueForBackgroundCheck(true, null, now));
        Assert.False(UpdateCheckService.IsDueForBackgroundCheck(true, now.AddHours(-2), now));
        Assert.True(UpdateCheckService.IsDueForBackgroundCheck(true, now.AddHours(-25), now));
        Assert.True(UpdateCheckService.IsDueForBackgroundCheck(true, now.AddMinutes(10), now));
    }

    [Fact]
    public void LastCheckedStateFile_RoundTripsAndRejectsOversizedState()
    {
        using var temp = TestDirectory.Create();
        var statePath = Path.Combine(temp.Path, "update-check.json");
        var expected = new DateTime(2026, 5, 5, 12, 30, 0, DateTimeKind.Utc);

        UpdateCheckService.WriteLastCheckedUtcToFile(statePath, expected);

        Assert.Equal(expected, UpdateCheckService.ReadLastCheckedUtcFromFile(statePath));

        File.WriteAllText(statePath, new string('x', 16 * 1024 + 1));
        Assert.Null(UpdateCheckService.ReadLastCheckedUtcFromFile(statePath));
    }

    [Fact]
    public async Task LastAttempt_KeepsTimeResultAndAnswerSize_BesideTheDailyGate_ForTheSystemReport()
    {
        const string json = """{"tag_name":"v99.0.0"}""";
        using var http = ClientReturningJson(json);
        var result = await UpdateCheckService.CheckAsync(http, FixedClock());
        Assert.Equal(Encoding.UTF8.GetByteCount(json), result.ResponseBytes);

        using var temp = TestDirectory.Create();
        var statePath = Path.Combine(temp.Path, "update-check.json");
        var gate = new DateTime(2026, 5, 4, 8, 0, 0, DateTimeKind.Utc);
        var when = new DateTime(2026, 5, 5, 12, 30, 0, DateTimeKind.Utc);
        UpdateCheckService.WriteLastCheckedUtcToFile(statePath, gate);
        UpdateCheckService.WriteLastAttemptToFile(statePath, new UpdateCheckService.CheckAttempt(when, "HTTP 503", null, 120));

        Assert.Equal(gate, UpdateCheckService.ReadLastCheckedUtcFromFile(statePath));
        var attempt = UpdateCheckService.ReadLastAttemptFromFile(statePath);
        var report = new StringBuilder();
        CliReport.AppendUpdateCheck(report, attempt);
        Assert.Contains("Last check:        2026-05-05 12:30:00 UTC", report.ToString(), StringComparison.Ordinal);
        Assert.Contains("Result:            failed: HTTP 503", report.ToString(), StringComparison.Ordinal);
        Assert.Contains("Answer size:       120 bytes", report.ToString(), StringComparison.Ordinal);

        UpdateCheckService.WriteLastCheckedUtcToFile(statePath, when);
        Assert.Equal(attempt, UpdateCheckService.ReadLastAttemptFromFile(statePath));
    }

    private static Func<DateTime> FixedClock()
        => () => new DateTime(2026, 5, 5, 12, 0, 0, DateTimeKind.Utc);

    private static HttpClient ClientReturningJson(string json)
        => ClientReturning(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

    private static HttpClient ClientReturning(HttpResponseMessage response)
        => new(new StubHandler((_, _) => Task.FromResult(response)));

    private static HttpClient ClientThrowing(Exception exception)
        => new(new StubHandler((_, _) => Task.FromException<HttpResponseMessage>(exception)));

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        {
            _send = send;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _send(request, cancellationToken);
    }

    private sealed class UnknownLengthJsonContent : HttpContent
    {
        private readonly byte[] _payload;

        public UnknownLengthJsonContent(string json)
        {
            _payload = Encoding.UTF8.GetBytes(json);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(_payload, 0, _payload.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }
}
